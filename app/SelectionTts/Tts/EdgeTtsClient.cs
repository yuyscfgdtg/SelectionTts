using System.Diagnostics;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using SelectionTts.Core;

namespace SelectionTts.Tts;

public sealed record SynthesisResult(byte[] Audio, int ElapsedMs, int Attempts);

/// <summary>
/// 直接实现 Edge 朗读接口（与 Python 版 edge-tts 相同的 WebSocket 协议）。
/// 音频边收边回调，同时解析 audio.metadata 里的词时间戳——进度条和剩余时间靠它，
/// 不是靠猜。
///
/// 注意：服务端 sentenceBoundary 和 wordBoundary 同时开启时只会返回 WordBoundary，
/// 所以这里只开 wordBoundary。
/// </summary>
public sealed class EdgeTtsClient : ISpeechSynthesizer, IDisposable
{
    private const string OutputFormat = "audio-24khz-48kbitrate-mono-mp3";

    /// <summary>连接成功后单帧的最长等待：服务端卡住不能把整个合成循环挂死。</summary>
    private static readonly TimeSpan IdleTimeout = TimeSpan.FromSeconds(15);

    /// <summary>
    /// 建立连接（DNS + TCP + TLS）的最长等待。
    /// 网络抖动时尽快失败交给上层重试，而不是让整篇卡在「正在合成 0%」。
    /// </summary>
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(4);

    /// <summary>单条 WebSocket 消息的硬上限，防止异常帧把内存撑爆。</summary>
    private const int MaxMessageBytes = 16 * 1024 * 1024;

    public string Name => "Edge";

    private int _healthCheckSeconds;

    private System.Threading.Timer? _healthTimer;

    private int _healthTimerStarted;

    private int _healthChecking;

    /// <summary>需要补的连接数：复查发现断了几条就补几条，补失败留到下一轮再试。</summary>
    private int _needWarm;

    public EdgeTtsClient(int healthCheckSeconds = AppSettings.EdgeHealthDefaultSeconds)
    {
        _healthCheckSeconds = Math.Clamp(
            healthCheckSeconds, AppSettings.EdgeHealthMinSeconds, AppSettings.EdgeHealthMaxSeconds);
    }

    /// <summary>设置页改了复查间隔：立刻按新间隔继续复查（正在跑的连接不受影响）。</summary>
    public void SetHealthCheckSeconds(int seconds)
    {
        var value = Math.Clamp(
            seconds, AppSettings.EdgeHealthMinSeconds, AppSettings.EdgeHealthMaxSeconds);

        if (value == _healthCheckSeconds)
        {
            return;
        }

        _healthCheckSeconds = value;

        if (_healthTimer is not null)
        {
            var period = TimeSpan.FromSeconds(value);
            _healthTimer.Change(period, period);
            Log.Info($"Edge 链路复查间隔改为 {value} 秒");
        }
    }

    /// <summary>第一次真的连上 Edge 之后才开始定时复查。</summary>
    private void EnsureHealthTimer()
    {
        if (Interlocked.Exchange(ref _healthTimerStarted, 1) == 1)
        {
            return;
        }

        var period = TimeSpan.FromSeconds(_healthCheckSeconds);
        _healthTimer = new System.Threading.Timer(_ => _ = CheckHealthAsync(), null, period, period);
        Log.Info($"Edge 链路定时复查已开启：每 {_healthCheckSeconds} 秒一次");
    }

    public void Dispose()
    {
        _healthTimer?.Dispose();
        _healthTimer = null;

        lock (_poolGate)
        {
            foreach (var session in _idleSessions)
            {
                session.Dispose();
            }

            _idleSessions.Clear();
        }
    }

    private static readonly string UserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 " +
        $"(KHTML, like Gecko) Chrome/{DrmToken.ChromiumVersion.Split('.')[0]}.0.0.0 " +
        $"Safari/537.36 Edg/{DrmToken.ChromiumVersion.Split('.')[0]}.0.0.0";

    /// <summary>
    /// 流式合成。音频到达就回调，不攒到最后。
    /// 只在"还没吐出任何音频"时重试——已经开始播了再重试会把同一句念两遍。
    ///
    /// 连接复用：旧入口的服务器池里约一半节点会建连后几秒无握手断开，而一条已经
    /// 连通的连接可以连续合成多句（每次发一段 Path:ssml，收到 Path:turn.end 算完）。
    /// 因此空闲连接放池子里，下一句优先复用；哪条断了就丢掉换新的。
    /// </summary>
    public async Task<SynthesisSummary> StreamAsync(
        string text,
        string voice,
        string rate,
        Action<ReadOnlyMemory<byte>> onAudio,
        Action<SpeechBoundary>? onBoundary,
        CancellationToken cancellationToken)
    {
        var watch = Stopwatch.StartNew();
        Exception? lastError = null;

        // 三次机会：坏节点断一次换条连接通常就能落到正常节点；连起来三次失败才交给上层重试一轮。
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            var emitted = 0;
            var session = TakeSession();

            try
            {
                var summary = await StreamOnSessionAsync(
                    session,
                    text,
                    voice,
                    rate,
                    buffer =>
                    {
                        Interlocked.Exchange(ref emitted, 1);
                        onAudio(buffer);
                    },
                    onBoundary,
                    cancellationToken);

                ReturnSession(session);
                EnsureHealthTimer();
                return summary with
                {
                    ElapsedMs = (int)watch.ElapsedMilliseconds,
                    Attempts = attempt,
                };
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                DiscardSession(session);
                throw;
            }
            catch (Exception ex)
            {
                DiscardSession(session);
                lastError = ex;
                Log.Warn($"Edge TTS 流式第 {attempt} 次失败：{ex.GetType().Name}: {ex.Message}");

                if (Volatile.Read(ref emitted) == 1)
                {
                    break;
                }
            }
        }

        throw lastError ?? new InvalidOperationException("Edge TTS 合成失败");
    }

    /// <summary>一条可复用的 Edge 连接。同一时间只服务于一个请求（由合成线程独占）。</summary>
    private sealed class Session : IDisposable
    {
        public ClientWebSocket Socket { get; } = new();

        public bool Connected;

        /// <summary>这条连接是否已经发过 speech.config（每条连接只需发一次）。</summary>
        public bool ConfigSent;

        public void Dispose()
        {
            try
            {
                Socket.Abort();
            }
            catch
            {
                // 连接已经坏了，Abort 失败也无所谓
            }

            try
            {
                Socket.Dispose();
            }
            catch
            {
                // ignore
            }
        }
    }

    private readonly object _poolGate = new();
    private readonly List<Session> _idleSessions = [];

    private Session TakeSession()
    {
        lock (_poolGate)
        {
            while (_idleSessions.Count > 0)
            {
                var candidate = _idleSessions[^1];
                _idleSessions.RemoveAt(_idleSessions.Count - 1);

                if (candidate.Connected && candidate.Socket.State == WebSocketState.Open)
                {
                    return candidate;
                }

                candidate.Dispose();
            }
        }

        return new Session();
    }

    private void ReturnSession(Session session)
    {
        if (!session.Connected || session.Socket.State != WebSocketState.Open)
        {
            DiscardSession(session);
            return;
        }

        lock (_poolGate)
        {
            if (_idleSessions.Count >= 6)
            {
                session.Dispose();
                return;
            }

            _idleSessions.Add(session);
        }
    }

    private void DiscardSession(Session session) => session.Dispose();

    /// <summary>
    /// 定时复查：把空闲连接逐条拎出来做一次极短的试读（一个字的 SSML + 等 turn.end），
    /// 正常就原样放回去，断开就丢掉并补一条新连接。正在合成中的连接不碰，掉线由合成重试兜底。
    /// </summary>
    private async Task CheckHealthAsync()
    {
        if (Interlocked.Exchange(ref _healthChecking, 1) == 1)
        {
            return;
        }

        try
        {
            List<Session> idle;
            lock (_poolGate)
            {
                idle = [.. _idleSessions];
                _idleSessions.Clear();
            }

            if (idle.Count == 0 && Volatile.Read(ref _needWarm) == 0)
            {
                return;
            }

            var healthy = 0;
            var broken = 0;

            foreach (var session in idle)
            {
                if (await ProbeSessionAsync(session).ConfigureAwait(false))
                {
                    healthy++;
                    ReturnSession(session);
                }
                else
                {
                    broken++;
                    DiscardSession(session);
                }
            }

            if (broken > 0)
            {
                Interlocked.Add(ref _needWarm, broken);
            }

            var reconnected = 0;

            while (Volatile.Read(ref _needWarm) > 0)
            {
                if (await WarmOneAsync().ConfigureAwait(false))
                {
                    Interlocked.Decrement(ref _needWarm);
                    reconnected++;
                }
                else
                {
                    break; // 网络还没恢复：下一轮复查再试
                }
            }

            if (broken > 0)
            {
                Log.Warn($"Edge 链路复查：{broken} 条已断开，已重连 {reconnected} 条" +
                         (Volatile.Read(ref _needWarm) > 0 ? $"，还有 {Volatile.Read(ref _needWarm)} 条等下一轮" : ""));
            }
            else if (healthy > 0)
            {
                Log.Info($"Edge 链路复查：{healthy} 条正常");
            }
        }
        catch (Exception ex)
        {
            Log.Warn($"Edge 链路复查出错：{ex.Message}");
        }
        finally
        {
            Interlocked.Exchange(ref _healthChecking, 0);
        }
    }

    /// <summary>对一个连接做一次极短试读：链路真通且能出音频才算正常。</summary>
    private async Task<bool> ProbeSessionAsync(Session session)
    {
        // 新建的连接还没连上，交给 StreamOnSessionAsync 去建连；已连上但状态不对的直接算断。
        if (session.Connected && session.Socket.State != WebSocketState.Open)
        {
            return false;
        }

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));

        try
        {
            var summary = await StreamOnSessionAsync(
                session,
                "嗯",
                VoiceCatalog.Default,
                "+0%",
                _ => { },
                null,
                timeout.Token).ConfigureAwait(false);

            return summary.AudioBytes > 0;
        }
        catch (Exception ex)
        {
            Log.Warn($"Edge 链路复查试读失败：{ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    /// <summary>新建一条连接并试读通过后才放进池子；连三次都不通算失败。</summary>
    private async Task<bool> WarmOneAsync()
    {
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            var candidate = new Session();

            if (await ProbeSessionAsync(candidate).ConfigureAwait(false))
            {
                ReturnSession(candidate);
                return true;
            }

            DiscardSession(candidate);
        }

        return false;
    }


    /// <summary>兼容旧调用：收完再返回。只有自检在用，正式朗读走 StreamAsync。</summary>
    public async Task<SynthesisResult> SynthesizeAsync(
        string text,
        string voice,
        string rate,
        CancellationToken cancellationToken)
    {
        using var audio = new MemoryStream();
        var summary = await StreamAsync(
            text,
            voice,
            rate,
            buffer => audio.Write(buffer.Span),
            null,
            cancellationToken);

        return new SynthesisResult(audio.ToArray(), summary.ElapsedMs, summary.Attempts);
    }

    private static async Task<SynthesisSummary> StreamOnSessionAsync(
        Session session,
        string text,
        string voice,
        string rate,
        Action<ReadOnlyMemory<byte>> onAudio,
        Action<SpeechBoundary>? onBoundary,
        CancellationToken cancellationToken)
    {
        var socket = session.Socket;

        if (!session.Connected)
        {
            var url =
                "wss://speech.platform.bing.com/consumer/speech/synthesize/readaloud/edge/v1" +
                $"?TrustedClientToken={DrmToken.TrustedClientToken}" +
                $"&Sec-MS-GEC={DrmToken.Generate()}" +
                $"&Sec-MS-GEC-Version={DrmToken.SecMsGecVersion}" +
                $"&ConnectionId={Guid.NewGuid():N}";

            socket.Options.SetRequestHeader("Pragma", "no-cache");
            socket.Options.SetRequestHeader("Cache-Control", "no-cache");
            socket.Options.SetRequestHeader("User-Agent", UserAgent);
            socket.Options.SetRequestHeader("Accept-Language", "en-US,en;q=0.9");
            socket.Options.SetRequestHeader("Origin", "chrome-extension://jdiccldimpdaibmpdkjnbmckianbfold");
            socket.Options.SetRequestHeader("Cookie", $"muid={Guid.NewGuid():N};");

            using var connectTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            connectTimeout.CancelAfter(ConnectTimeout);
            await socket.ConnectAsync(new Uri(url), connectTimeout.Token);
            session.Connected = true;
        }
        else if (socket.State != WebSocketState.Open)
        {
            throw new InvalidOperationException("Edge 连接已关闭");
        }

        if (!session.ConfigSent)
        {
            await SendTextAsync(socket, BuildConfigMessage(), cancellationToken);
            session.ConfigSent = true;
        }

        await SendTextAsync(socket, BuildSsmlMessage(text, voice, rate), cancellationToken);

        var buffer = new byte[32 * 1024];
        var audioBytes = 0;
        var boundaryCount = 0;

        while (socket.State == WebSocketState.Open && !cancellationToken.IsCancellationRequested)
        {
            using var message = new MemoryStream();
            WebSocketReceiveResult result;
            do
            {
                // 每帧都有空闲超时：连接建立后服务端不发数据时，这一句按失败处理，
                // 由上层重试/跳过，而不是让合成循环永久等待。
                result = await socket
                    .ReceiveAsync(new ArraySegment<byte>(buffer), cancellationToken)
                    .WaitAsync(IdleTimeout, cancellationToken)
                    .ConfigureAwait(false);

                if (result.MessageType == WebSocketMessageType.Close)
                {
                    // 服务端关了连接：这一轮没收到 turn.end，按连接失败处理（不再复用）
                    await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None);
                    break;
                }

                if (message.Length + result.Count > MaxMessageBytes)
                {
                    throw new InvalidOperationException(
                        $"Edge 返回的消息超过 {MaxMessageBytes / (1024 * 1024)} MB，已断开");
                }

                message.Write(buffer, 0, result.Count);
            }
            while (!result.EndOfMessage);

            if (result.MessageType == WebSocketMessageType.Close)
            {
                break;
            }

            if (message.Length == 0)
            {
                continue;
            }

            var payload = message.GetBuffer();

            if (result.MessageType == WebSocketMessageType.Text)
            {
                var header = Encoding.UTF8.GetString(payload, 0, (int)message.Length);
                if (header.Contains("Path:turn.end", StringComparison.Ordinal))
                {
                    break;
                }

                if (header.Contains("Path:audio.metadata", StringComparison.Ordinal))
                {
                    var split = header.IndexOf("\r\n\r\n", StringComparison.Ordinal);
                    if (split >= 0)
                    {
                        boundaryCount += ParseMetadata(header[(split + 4)..], onBoundary);
                    }
                }

                // turn.start / speech.config / 其它文本帧都不含音频
                continue;
            }

            // 二进制帧：2 字节头长度（大端）+ 头文本 + 音频数据
            if (message.Length <= 2)
            {
                continue;
            }

            var headerLength = (payload[0] << 8) | payload[1];
            var audioStart = 2 + headerLength;
            var frameLength = (int)message.Length;
            if (audioStart >= frameLength)
            {
                continue;
            }

            var frameHeader = Encoding.ASCII.GetString(
                payload, 2, Math.Min(headerLength, frameLength - 2));
            if (!frameHeader.Contains("Path:audio", StringComparison.Ordinal))
            {
                continue;
            }

            var length = frameLength - audioStart;
            audioBytes += length;
            onAudio(new ReadOnlyMemory<byte>(payload, audioStart, length));
        }

        if (audioBytes == 0)
        {
            throw new InvalidOperationException("Edge TTS 没有返回音频");
        }

        return new SynthesisSummary(audioBytes, boundaryCount, 0, 1);
    }

    /// <summary>
    /// 解析 audio.metadata 的正文：
    /// {"Metadata":[{"Type":"WordBoundary","Data":{"Offset":1000000,"Duration":3375000,
    ///  "text":{"Text":"第一","Length":2,"BoundaryType":"WordBoundary"}}}]}
    /// </summary>
    private static int ParseMetadata(string json, Action<SpeechBoundary>? onBoundary)
    {
        if (onBoundary is null)
        {
            return 0;
        }

        try
        {
            using var document = JsonDocument.Parse(json);
            if (!document.RootElement.TryGetProperty("Metadata", out var items) ||
                items.ValueKind != JsonValueKind.Array)
            {
                return 0;
            }

            var count = 0;
            foreach (var item in items.EnumerateArray())
            {
                if (!item.TryGetProperty("Type", out var typeElement))
                {
                    continue;
                }

                var type = typeElement.GetString();
                if (type is not ("WordBoundary" or "SentenceBoundary"))
                {
                    continue;
                }

                if (!item.TryGetProperty("Data", out var data))
                {
                    continue;
                }

                var offset = data.TryGetProperty("Offset", out var offsetElement) &&
                             offsetElement.TryGetInt64(out var offsetValue)
                    ? offsetValue
                    : 0;

                var duration = data.TryGetProperty("Duration", out var durationElement) &&
                               durationElement.TryGetInt64(out var durationValue)
                    ? durationValue
                    : 0;

                var text = "";
                if (data.TryGetProperty("text", out var textElement) &&
                    textElement.ValueKind == JsonValueKind.Object)
                {
                    if (textElement.TryGetProperty("Text", out var value))
                    {
                        text = value.GetString() ?? "";
                    }
                }

                onBoundary(new SpeechBoundary(offset, duration, text));
                count++;
            }

            return count;
        }
        catch (JsonException ex)
        {
            Log.Warn($"解析音频时间戳失败：{ex.Message}");
            return 0;
        }
    }

    private static Task SendTextAsync(ClientWebSocket socket, string payload, CancellationToken ct) =>
        socket.SendAsync(
            new ArraySegment<byte>(Encoding.UTF8.GetBytes(payload)),
            WebSocketMessageType.Text,
            true,
            ct);

    private static string BuildConfigMessage()
    {
        var config =
            "{\"context\":{\"synthesis\":{\"audio\":{" +
            "\"metadataoptions\":{\"sentenceBoundaryEnabled\":\"false\",\"wordBoundaryEnabled\":\"true\"}," +
            "\"outputFormat\":\"" + OutputFormat + "\"}}}}";

        return $"X-Timestamp:{Timestamp()}\r\n" +
               "Content-Type:application/json; charset=utf-8\r\n" +
               "Path:speech.config\r\n\r\n" +
               config;
    }

    private static string BuildSsmlMessage(string text, string voice, string rate)
    {
        var ssml =
            "<speak version='1.0' xmlns='http://www.w3.org/2001/10/synthesis' xml:lang='en-US'>" +
            $"<voice name='{Escape(voice)}'>" +
            $"<prosody pitch='+0Hz' rate='{Escape(rate)}' volume='+0%'>" +
            Escape(text) +
            "</prosody></voice></speak>";

        return $"X-RequestId:{Guid.NewGuid():N}\r\n" +
               "Content-Type:application/ssml+xml\r\n" +
               $"X-Timestamp:{DateTime.UtcNow:yyyy-MM-ddTHH:mm:ss.fffZ}\r\n" +
               "Path:ssml\r\n\r\n" +
               ssml;
    }

    private static string Timestamp() =>
        DateTime.UtcNow.ToString("ddd MMM dd yyyy HH:mm:ss 'GMT+0000 (Coordinated Universal Time)'",
            System.Globalization.CultureInfo.InvariantCulture);

    private static string Escape(string text) =>
        text.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;")
            .Replace("\"", "&quot;").Replace("'", "&apos;");
}
