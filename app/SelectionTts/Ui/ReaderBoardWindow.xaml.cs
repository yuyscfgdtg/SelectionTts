using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Threading;
using SelectionTts.Core;
using Brush = System.Windows.Media.Brush;
using Brushes = System.Windows.Media.Brushes;
using Color = System.Windows.Media.Color;
using Cursors = System.Windows.Input.Cursors;
using MouseEventArgs = System.Windows.Input.MouseEventArgs;
using Point = System.Windows.Point;

namespace SelectionTts.Ui;

/// <summary>
/// 朗读板：常驻浮窗，显示当前朗读目标、合成进度和"读到哪个子句"。
///
/// 关键约束：不抢焦点。用 WS_EX_NOACTIVATE + SW_SHOWNOACTIVATE 显示，
/// 复制时焦点仍留在原来的程序里，光标不会跳。
///
/// 正文按板子宽度自己折行，行内再按标点切成子句：
/// 读到哪个子句哪个子句变绿，点哪就从那个子句的第一个字开始读。
/// 行只是排版单位，子句才是跳转和高亮的单位。
/// </summary>
public partial class ReaderBoardWindow : Window
{
    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_NOACTIVATE = 0x08000000;
    private const int WS_EX_TOOLWINDOW = 0x00000080;

    /// <summary>420 宽时的基准字号与行高；实际值按窗口宽度等比缩放。</summary>
    private const double BaseWidth = 420;

    private const double BaseFontSize = 13.5;

    private const double BaseLineHeight = 21;

    private const double MinScale = 0.85;

    private const double MaxScale = 2.15;

    /// <summary>距窗口边缘多少 DIP 以内算拖拽缩放区域。</summary>
    private const double ResizeBorder = 5;

    /// <summary>
    /// 高亮比声音晚多少毫秒切换。语音起音总比"位置到点"慢一点点，
    /// 高亮跟着略晚更顺眼；做成常量，试听不满意随时调。
    /// </summary>
    private const double HighlightLagMs = 50;

    private const int WM_NCHITTEST = 0x0084;

    private const int HTCLIENT = 1;
    private const int HTLEFT = 10;
    private const int HTRIGHT = 11;
    private const int HTTOP = 12;
    private const int HTTOPLEFT = 13;
    private const int HTTOPRIGHT = 14;
    private const int HTBOTTOM = 15;
    private const int HTBOTTOMLEFT = 16;
    private const int HTBOTTOMRIGHT = 17;

    /// <summary>粒子球样式固定用这个窗口尺寸：上面球、下面一行字幕。</summary>
    private const double BallModeWidth = 420;

    private const double BallModeHeight = 380;

    private static readonly Brush BoardBackground =
        Freeze(new SolidColorBrush(Color.FromArgb(0xFA, 0x18, 0x1B, 0x1F)));

    private static readonly Brush BoardBorderBrush =
        Freeze(new SolidColorBrush(Color.FromArgb(0x2E, 0xFF, 0xFF, 0xFF)));

    private static readonly Brush SubtitleNormal = Freeze(new SolidColorBrush(Color.FromRgb(0xF9, 0xFA, 0xFB)));
    private static readonly Brush SubtitleDim = Freeze(new SolidColorBrush(Color.FromRgb(0x9C, 0xA3, 0xAF)));
    private static readonly Brush SubtitlePaused = Freeze(new SolidColorBrush(Color.FromRgb(0xF5, 0xA5, 0x24)));
    private static readonly Brush SubtitleFailed = Freeze(new SolidColorBrush(Color.FromRgb(0xEF, 0x44, 0x44)));

    private static readonly char[] SubtitleEdgeTrim =
    [
        ' ', '\t', '\u3000', '，', '。', '！', '？', '；', '：', '、', ',', '.', '!', '?', ';', ':', '～', '~', '—',
        '“', '”', '‘', '’', '"', '\'', '（', '）', '(', ')', '【', '】', '[', ']', '《', '》', '〈', '〉', '「', '」', '『', '』',
    ];

    private readonly DropShadowEffect _boardShadow = new()
    {
        BlurRadius = 18,
        ShadowDepth = 3,
        Opacity = 0.45,
        Color = Colors.Black,
    };

    private static readonly Brush ActiveBackground =
        Freeze(new SolidColorBrush(Color.FromArgb(0x3A, 0x3D, 0xDC, 0x84)));

    private static readonly Brush HoverBackground =
        Freeze(new SolidColorBrush(Color.FromArgb(0x14, 0xFF, 0xFF, 0xFF)));

    private static readonly Brush NormalForeground =
        Freeze(new SolidColorBrush(Color.FromRgb(0xD1, 0xD5, 0xDB)));

    private static readonly Brush ActiveForeground =
        Freeze(new SolidColorBrush(Color.FromRgb(0xF9, 0xFA, 0xFB)));

    private static readonly Brush DotIdle =
        Freeze(new SolidColorBrush(Color.FromRgb(0x4B, 0x55, 0x63)));

    private static readonly Brush DotLive =
        Freeze(new SolidColorBrush(Color.FromRgb(0x3D, 0xDC, 0x84)));

    private static readonly Brush DotPaused =
        Freeze(new SolidColorBrush(Color.FromRgb(0xF5, 0xA5, 0x24)));

    private static readonly Brush DotPreparing =
        Freeze(new SolidColorBrush(Color.FromRgb(0x60, 0xA5, 0xFA)));

    private static readonly Brush DotFailed =
        Freeze(new SolidColorBrush(Color.FromRgb(0xEF, 0x44, 0x44)));

    private sealed record LineView(TextBlock Element, int Start, int End, int Index, string Text);

    /// <summary>一行里按子句切出来的一段文字：高亮的最小单位，跨行子句会拆成多段。</summary>
    private sealed record Piece(Run Run, int Start, int End, TextBlock Line, int LineIndex);

    private readonly AppSettings _settings;
    private readonly ReaderService _reader;
    private readonly DispatcherTimer _timer;
    private readonly DispatcherTimer _resizeTimer;
    private readonly DispatcherTimer _persistTimer;
    private readonly List<Piece> _pieces = [];
    private readonly List<Piece> _activePieces = [];
    private readonly HashSet<int> _activeLines = [];

    private HwndSource? _hwndSource;
    private double _bodyFontSize = BaseFontSize;
    private double _bodyLineHeight = BaseLineHeight;
    private double _renderedScale = 1;
    private string _renderedText = "";
    private double _renderedWidth;
    private IReadOnlyList<Clause> _clauses = [];
    private int _lineCount;
    private int _activeClause = -1;
    private int _pendingClause = -1;
    private long _pendingClauseAt;
    private bool _enabled;
    private string _hotkeyText = "Ctrl+Alt+R";
    private long _lastUserScrollAt;
    private Point _dragStartScreen;
    private Point _dragStartWindow;
    private bool _dragging;

    private bool _ballMode;
    private string _style = AppSettings.StyleBoard;
    private bool _ballDragging;
    private Point _ballDragStartScreen;
    private Point _ballDragStartWindow;
    private string _ballSubtitleText = "";
    private Brush _ballSubtitleBrush = SubtitleNormal;

    public ReaderBoardWindow(AppSettings settings, ReaderService reader)
    {
        _settings = settings;
        _reader = reader;

        InitializeComponent();
        ApplyStoredSize();
        RestorePosition();

        CloseButton.Click += (_, _) => HideBoard();
        PauseButton.Click += (_, _) => TogglePauseRequested?.Invoke();
        StopButton.Click += (_, _) => ToggleMaster?.Invoke();
        StyleButton.Click += (_, _) => ToggleStyle();

        // 粒子球样式：左键拖动球/字幕挪位置，右键切回文字板
        BallPanel.MouseLeftButtonDown += OnBallMouseDown;
        BallPanel.MouseMove += OnBallMouseMove;
        BallPanel.MouseLeftButtonUp += OnBallMouseUp;
        BallPanel.MouseRightButtonUp += (_, e) =>
        {
            if (_ballMode)
            {
                e.Handled = true;
                SetStyle(AppSettings.StyleBoard);
            }
        };

        Header.MouseLeftButtonDown += OnHeaderMouseDown;
        Header.MouseMove += OnHeaderMouseMove;
        Header.MouseLeftButtonUp += OnHeaderMouseUp;
        PreviewMouseWheel += (_, _) => _lastUserScrollAt = Environment.TickCount64;
        // 拖滑块 / 点轨道也算用户自己在滚，别让自动跟随马上把视图拽回去
        Scroller.PreviewMouseDown += (_, _) => _lastUserScrollAt = Environment.TickCount64;
        Scroller.SizeChanged += (_, _) => ScheduleRelayout();
        SizeChanged += OnWindowSizeChanged;

        // 一帧一次：子句高亮要跟声音贴近，150ms 的肉眼可见延迟不够用
        _timer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(16),
        };
        _timer.Tick += (_, _) => Render();
        _timer.Start();

        // 拖动窗口时尺寸不变，但会被反复触发；用一个短延迟把连续变化合并成一次排版
        _resizeTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(180),
        };
        _resizeTimer.Tick += (_, _) =>
        {
            _resizeTimer.Stop();
            RelayoutIfNeeded();
        };

        // 尺寸写回配置也防抖：拖拽过程中每帧都写盘既慢又没必要
        _persistTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(500),
        };
        _persistTimer.Tick += (_, _) =>
        {
            _persistTimer.Stop();
            PersistSizeIfChanged();
        };

        // 上次退出时是粒子球：启动直接按球显示
        if (_settings.BoardStyle == AppSettings.StyleBall)
        {
            ApplyStyle(AppSettings.StyleBall, persist: false);
        }
    }

    /// <summary>板子上的"停止/启动"就是软件总开关，由 App 接到 SetWatching。</summary>
    public event Action? ToggleMaster;

    /// <summary>板子上的"暂停/继续"，和暂停热键共用 App 里的同一个入口。</summary>
    public event Action? TogglePauseRequested;

    /// <summary>样式切换后通知外部（托盘菜单文案）。</summary>
    public event Action<string>? StyleChanged;

    /// <summary>当前样式：board = 文字板，ball = 粒子悬浮球。</summary>
    public string CurrentStyle => _style;

    /// <summary>文字板上的按钮和托盘菜单共用：两种样式来回切。</summary>
    public void ToggleStyle() =>
        SetStyle(_ballMode ? AppSettings.StyleBoard : AppSettings.StyleBall);

    public void SetStyle(string style)
    {
        var target = style == AppSettings.StyleBall ? AppSettings.StyleBall : AppSettings.StyleBoard;
        if (target == _style && (target == AppSettings.StyleBall) == _ballMode)
        {
            return;
        }

        ApplyStyle(target, persist: true);
    }

    private void ApplyStyle(string style, bool persist)
    {
        var ball = style == AppSettings.StyleBall;
        var changed = ball != _ballMode;

        _style = ball ? AppSettings.StyleBall : AppSettings.StyleBoard;

        if (changed)
        {
            if (ball)
            {
                _persistTimer.Stop();
                _ballMode = true;

                ResizeMode = ResizeMode.NoResize;
                BoardPanel.Visibility = Visibility.Collapsed;
                BallPanel.Visibility = Visibility.Visible;

                // 背景完全透明：去掉底板、边框、阴影，只留球和字幕
                Root.Background = Brushes.Transparent;
                Root.BorderBrush = Brushes.Transparent;
                Root.BorderThickness = new Thickness(0);
                Root.CornerRadius = new CornerRadius(0);
                Root.Effect = null;

                MinWidth = 0;
                MinHeight = 0;
                MaxWidth = double.PositiveInfinity;
                MaxHeight = double.PositiveInfinity;
                Width = BallModeWidth;
                Height = BallModeHeight;
                ClampToVirtualScreen();
                ResetBallSubtitle();
            }
            else
            {
                _ballMode = false;
                BallView.SetLevel(0);

                ResizeMode = ResizeMode.CanResize;
                BoardPanel.Visibility = Visibility.Visible;
                BallPanel.Visibility = Visibility.Collapsed;

                Root.Background = BoardBackground;
                Root.BorderBrush = BoardBorderBrush;
                Root.BorderThickness = new Thickness(1);
                Root.CornerRadius = new CornerRadius(10);
                Root.Effect = _boardShadow;

                MinWidth = AppSettings.BoardMinWidth;
                MinHeight = AppSettings.BoardMinHeight;
                ApplyStoredSize();
                ClampToVirtualScreen();

                _renderedScale = -1;
                if (IsVisible)
                {
                    UpdateLayout();
                    RelayoutIfNeeded();
                }
            }
        }

        if (persist)
        {
            _settings.BoardStyle = _style;
            _ = SettingsStore.Save(_settings);
            Log.Info($"朗读板样式：{(_ballMode ? "粒子悬浮球" : "文字板")}");
        }

        StyleChanged?.Invoke(_style);

        if (IsVisible)
        {
            UpdateLayout();
            Render();
        }
    }

    public void SetEnabled(bool enabled)
    {
        _enabled = enabled;
        Render();
    }

    /// <summary>底部提示跟着当前热键走，改过热键之后不会显示旧组合。</summary>
    public void SetHotkeyText(string text)
    {
        _hotkeyText = string.IsNullOrWhiteSpace(text) ? "" : text;
        HintText.Text = _hotkeyText.Length == 0 ? "未设置热键" : $"{_hotkeyText} 开关";
    }

    /// <summary>
    /// 设置里「恢复默认尺寸」保存后调用：按配置里的尺寸重设窗口，
    /// 并把位置夹回可见区域（窄了之后可能超出屏幕边缘）。
    /// </summary>
    public void ApplySavedSize()
    {
        // 球模式用固定尺寸，文字板尺寸等切回去时再套
        if (_ballMode)
        {
            return;
        }

        ApplyStoredSize();
        ClampToVirtualScreen();

        // 尺寸可能是在板子隐藏时改的，此时不会触发 SizeChanged 重排；
        // 标记字号失效，显示后按新宽度重算。
        _renderedScale = -1;

        if (IsVisible)
        {
            UpdateLayout();
            RelayoutIfNeeded();
        }
    }

    /// <summary>套用上次退出时的尺寸；上限跟着当前屏幕走，不写死在配置里。</summary>
    private void ApplyStoredSize()
    {
        var area = SystemParameters.WorkArea;

        var maxWidth = Math.Max(AppSettings.BoardMinWidth, Math.Min(AppSettings.BoardMaxWidth, area.Width));
        var maxHeight = Math.Max(AppSettings.BoardMinHeight, area.Height);

        MaxWidth = maxWidth;
        MaxHeight = maxHeight;

        Width = Math.Clamp(_settings.BoardWidth, AppSettings.BoardMinWidth, maxWidth);
        Height = Math.Clamp(_settings.BoardHeight, AppSettings.BoardMinHeight, maxHeight);
    }

    /// <summary>字号比例：只跟宽度走，拖高只是多显示几行。</summary>
    private double CurrentScale() =>
        double.IsNaN(Width) || Width <= 0
            ? 1
            : Math.Clamp(Width / BaseWidth, MinScale, MaxScale);

    private void OnWindowSizeChanged(object sender, SizeChangedEventArgs e)
    {
        // 球模式的尺寸固定，不写回文字板的尺寸配置
        if (_ballMode)
        {
            return;
        }

        // 只拖高度时不需要重新折行，但尺寸要照样记住
        _persistTimer.Stop();
        _persistTimer.Start();

        if (e.WidthChanged)
        {
            ScheduleRelayout();
        }
    }

    private void PersistSizeIfChanged()
    {
        if (_ballMode)
        {
            return;
        }

        var width = (int)Math.Round(Width);
        var height = (int)Math.Round(Height);

        if (width == _settings.BoardWidth && height == _settings.BoardHeight)
        {
            return;
        }

        _settings.BoardWidth = width;
        _settings.BoardHeight = height;
        _ = SettingsStore.Save(_settings);
        Log.Info($"朗读板尺寸：{width}×{height}");
    }

    public void ShowBoard()
    {
        if (!IsVisible)
        {
            ClampToVirtualScreen();
            Show();
            UpdateLayout();
        }

        _settings.BoardVisible = true;
        _ = SettingsStore.Save(_settings);

        // 显示时补一次排版：隐藏期间改过尺寸/字号的话，这里必须重算
        RelayoutIfNeeded();
        Render();
    }

    public bool IsBoardVisible => IsVisible;

    public void ToggleBoard()
    {
        if (IsVisible)
        {
            HideBoard();
        }
        else
        {
            ShowBoard();
        }
    }

    private void HideBoard()
    {
        Hide();
        _settings.BoardVisible = false;
        _ = SettingsStore.Save(_settings);
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);

        var handle = new WindowInteropHelper(this).Handle;
        var style = GetWindowLong(handle, GWL_EXSTYLE);
        SetWindowLong(handle, GWL_EXSTYLE, style | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW);

        // WindowStyle=None 的窗口没有系统边框，自己告诉系统哪几个像素是拖拽边
        _hwndSource = HwndSource.FromHwnd(handle);
        _hwndSource?.AddHook(WndProc);
    }

    protected override void OnClosed(EventArgs e)
    {
        _hwndSource?.RemoveHook(WndProc);
        _hwndSource = null;
        base.OnClosed(e);
    }

    /// <summary>
    /// 把靠近边缘的鼠标位置翻译成系统的缩放命中码（HTLEFT/HTBOTTOMRIGHT…），
    /// 之后由 Windows 自己完成拖拽缩放，光标形状和跟手程度都是原生的。
    /// </summary>
    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg != WM_NCHITTEST)
        {
            return IntPtr.Zero;
        }

        // 粒子球没有边框可拖缩放：不做边缘命中，正常当客户区处理
        if (_ballMode)
        {
            return IntPtr.Zero;
        }

        // lParam 低字是 x、高字是 y（屏幕坐标，多显示器可能是负数，所以要按 short 解）
        var packed = lParam.ToInt64();
        var screenX = unchecked((short)(packed & 0xFFFF));
        var screenY = unchecked((short)((packed >> 16) & 0xFFFF));

        var local = PointFromScreen(new Point(screenX, screenY));
        var width = ActualWidth > 0 ? ActualWidth : Width;
        var height = ActualHeight > 0 ? ActualHeight : Height;

        var nearLeft = local.X <= ResizeBorder;
        var nearRight = local.X >= width - ResizeBorder;
        var nearTop = local.Y <= ResizeBorder;
        var nearBottom = local.Y >= height - ResizeBorder;

        var hit = (nearTop, nearBottom, nearLeft, nearRight) switch
        {
            (true, _, true, _) => HTTOPLEFT,
            (true, _, _, true) => HTTOPRIGHT,
            (_, true, true, _) => HTBOTTOMLEFT,
            (_, true, _, true) => HTBOTTOMRIGHT,
            (true, _, _, _) => HTTOP,
            (_, true, _, _) => HTBOTTOM,
            (_, _, true, _) => HTLEFT,
            (_, _, _, true) => HTRIGHT,
            _ => HTCLIENT,
        };

        if (hit == HTCLIENT)
        {
            return IntPtr.Zero;
        }

        handled = true;
        return new IntPtr(hit);
    }

    private void Render()
    {
        if (_ballMode)
        {
            RenderBall();
            return;
        }

        if (!_enabled)
        {
            RenderDisabled();
            return;
        }

        var state = _reader.GetState();

        PauseButton.IsEnabled = state.Status
            is ReadStatus.Preparing or ReadStatus.Playing or ReadStatus.Paused;
        PauseButton.Content = state.Status == ReadStatus.Paused ? "继续" : "暂停";

        // 右按钮永远是总开关：亮着显示"停止"，关掉之后显示"启动"
        StopButton.IsEnabled = true;
        StopButton.Content = "停止";

        StatusText.Text = state.Status == ReadStatus.Preparing
            ? $"正在合成 {(int)Math.Round(state.SynthesisProgress * 100)}%"
            : state.StatusText;

        StatusDot.Fill = state.Status switch
        {
            ReadStatus.Preparing => DotPreparing,
            ReadStatus.Playing => DotLive,
            ReadStatus.Completed => DotLive,
            ReadStatus.Paused => DotPaused,
            ReadStatus.Failed => DotFailed,
            _ => DotIdle,
        };

        if (state.CharCount == 0)
        {
            ClearLines();
            MetaText.Text = "复制文本后自动朗读";
            ProgressFill.Width = 0;
            return;
        }

        if (state.Text != _renderedText)
        {
            RebuildLines(state.Text, state.Clauses);
        }
        else if (_renderedText.Length > 0 && NeedsRelayout())
        {
            // 尺寸/字号变了但没触发 SizeChanged（例如隐藏时改了设置）：这里自愈
            RebuildLines(_renderedText, state.Clauses);
        }

        MetaText.Text = state.Status switch
        {
            ReadStatus.Preparing => $"已合成 {state.SynthChars}/{state.SynthTotal} 字",
            ReadStatus.Completed => state.SynthesisDone
                ? $"共 {state.CharCount} 字"
                : $"补合成 {(int)Math.Round(state.SynthesisProgress * 100)}%",
            ReadStatus.Failed => state.Error ?? "",
            _ => $"剩余 {FormatSeconds(state.RemainingSeconds)}",
        };

        // 进度条只表示"引擎合成到哪了"；全部缓存好才收起。
        var showBar = state.CharCount > 0 &&
                      !state.SynthesisDone &&
                      state.Status != ReadStatus.Failed;
        ProgressFill.Width = showBar
            ? Math.Max(0, ProgressTrack.ActualWidth * state.SynthesisProgress)
            : 0;

        UpdateHighlight(state.CharIndex, state.Status);
    }

    /// <summary>
    /// 高亮跟着播放位置走，只覆盖当前子句。
    ///
    /// 向前推进时故意晚 <see cref="HighlightLagMs"/> 毫秒再切：语音起音比"位置到点"
    /// 慢一点点，高亮略晚更贴合听感。跳转/回退/暂停时立刻生效，
    /// 否则点了半天高亮还停在原处。
    /// </summary>
    private void UpdateHighlight(int charIndex, ReadStatus status)
    {
        if (_clauses.Count == 0)
        {
            SetActiveClause(-1);
            return;
        }

        var index = ClauseMap.IndexOf(_clauses, charIndex);
        if (index < 0)
        {
            SetActiveClause(-1);
            return;
        }

        var playing = status is ReadStatus.Playing or ReadStatus.Preparing;
        if (!playing || index <= _activeClause)
        {
            _pendingClause = -1;
            SetActiveClause(index);
            return;
        }

        if (_pendingClause < 0)
        {
            _pendingClause = index;
            _pendingClauseAt = Environment.TickCount64;
            return;
        }

        if (index > _pendingClause)
        {
            // 目标又往前走了：只更新目标、不重置计时，避免短子句把高亮饿死
            _pendingClause = index;
        }

        if (Environment.TickCount64 - _pendingClauseAt >= HighlightLagMs)
        {
            var target = _pendingClause;
            _pendingClause = -1;
            SetActiveClause(target);
        }
    }

    private void RenderDisabled()
    {
        StatusText.Text = "已关闭";
        MetaText.Text = _hotkeyText.Length == 0
            ? "在托盘菜单启用朗读"
            : $"按 {_hotkeyText} 启用朗读";
        StatusDot.Fill = DotIdle;

        PauseButton.IsEnabled = false;
        PauseButton.Content = "暂停";

        // 关掉之后还能从板子上打开，不用再按热键
        StopButton.IsEnabled = true;
        StopButton.Content = "启动";

        ProgressFill.Width = 0;

        if (_renderedText.Length > 0)
        {
            ClearLines();
        }
    }

    private static string FormatSeconds(double seconds)
    {
        var span = TimeSpan.FromSeconds(Math.Max(0, seconds));
        return span.TotalHours >= 1
            ? $"{(int)span.TotalHours}:{span.Minutes:00}:{span.Seconds:00}"
            : $"{span.Minutes:00}:{span.Seconds:00}";
    }

    private void ScheduleRelayout()
    {
        if (!IsVisible || _renderedText.Length == 0)
        {
            return;
        }

        if (!NeedsRelayout())
        {
            return;
        }

        _resizeTimer.Stop();
        _resizeTimer.Start();
    }

    private void RelayoutIfNeeded()
    {
        if (_renderedText.Length == 0)
        {
            return;
        }

        if (NeedsRelayout())
        {
            RebuildLines(_renderedText, _clauses);
        }
    }

    /// <summary>宽度或字号比例变了都要重新折行。</summary>
    private bool NeedsRelayout() =>
        Math.Abs(AvailableWidth() - _renderedWidth) >= 2 ||
        Math.Abs(CurrentScale() - _renderedScale) >= 0.01;

    private double AvailableWidth()
    {
        // 预留滚动条宽度：文本不该跑到滑块下面去
        const double ScrollGutter = 10;

        var viewport = Scroller.ViewportWidth;
        if (viewport > 32)
        {
            return Math.Max(80, viewport - ScrollGutter - 4);
        }

        return Math.Max(80, Scroller.ActualWidth - 28);
    }

    private void ClearLines()
    {
        _renderedText = "";
        _activeClause = -1;
        _pendingClause = -1;
        _clauses = [];
        _lineCount = 0;
        _pieces.Clear();
        _activePieces.Clear();
        _activeLines.Clear();
        BlocksPanel.Children.Clear();
    }

    private void RebuildLines(string text, IReadOnlyList<Clause> clauses)
    {
        var width = AvailableWidth();
        var scale = CurrentScale();
        _bodyFontSize = Math.Round(BaseFontSize * scale, 1);
        _bodyLineHeight = Math.Round(BaseLineHeight * scale, 1);

        _renderedText = text;
        _renderedWidth = width;
        _renderedScale = scale;
        _clauses = clauses;
        _activeClause = -1;
        _pendingClause = -1;
        _lineCount = 0;
        _pieces.Clear();
        _activePieces.Clear();
        _activeLines.Clear();
        BlocksPanel.Children.Clear();

        var typeface = new Typeface(FontFamily, FontStyle, FontWeight, FontStretch);
        var dpi = VisualTreeHelper.GetDpi(this);
        var layout = BoardTextLayout.Build(text, width, typeface, _bodyFontSize, dpi.PixelsPerDip);
        var clauseIndex = 0;

        foreach (var line in layout)
        {
            var element = new TextBlock
            {
                FontSize = _bodyFontSize,
                LineHeight = _bodyLineHeight,
                TextWrapping = TextWrapping.NoWrap,
                Foreground = NormalForeground,
                Background = Brushes.Transparent,
                Padding = new Thickness(0),
                Margin = new Thickness(0),
                Cursor = Cursors.Hand,
            };

            var view = new LineView(
                element, line.Start, line.Start + Math.Max(1, line.Length), _lineCount, line.Text);

            if (line.Text.Length == 0)
            {
                element.Text = "\u00A0";
            }
            else
            {
                BuildClauseRuns(element, view, line.Text, clauses, ref clauseIndex);
            }

            element.MouseLeftButtonUp += (_, e) =>
            {
                if (!_enabled)
                {
                    return;
                }

                if (view.Text.Length == 0)
                {
                    return;
                }

                // 点击位置 → 所在子句 → 交给 ReaderService 从子句首字开始读
                var local = BoardTextLayout.CharIndexAt(
                    view.Text, e.GetPosition(element).X, typeface, _bodyFontSize, dpi.PixelsPerDip);

                // 点在行末空白里：按"点空白忽略"处理，不跳转
                if (local < 0)
                {
                    return;
                }

                local = Math.Min(local, view.Text.Length - 1);

                var global = view.Start + local;
                var clause = ClauseMap.IndexOf(_clauses, global);
                var target = clause >= 0 ? _clauses[clause].Start : global;

                _reader.JumpTo(target);
            };

            element.MouseEnter += (_, _) =>
            {
                if (!_activeLines.Contains(view.Index))
                {
                    element.Background = HoverBackground;
                }
            };

            element.MouseLeave += (_, _) =>
            {
                if (!_activeLines.Contains(view.Index))
                {
                    element.Background = Brushes.Transparent;
                }
            };

            _lineCount++;
            BlocksPanel.Children.Add(element);
        }
    }

    /// <summary>
    /// 把一行的文字按子句边界拆成多个 Run。跨行的子句会在两行各有一个 Run，
    /// 高亮时两段同时变色，所以"高亮的是一句话"而不是"一行字"。
    /// </summary>
    private void BuildClauseRuns(
        TextBlock element,
        LineView view,
        string lineText,
        IReadOnlyList<Clause> clauses,
        ref int clauseIndex)
    {
        var lineEnd = view.Start + lineText.Length;
        var cursor = view.Start;

        while (clauseIndex < clauses.Count && clauses[clauseIndex].End <= cursor)
        {
            clauseIndex++;
        }

        var index = clauseIndex;

        while (cursor < lineEnd)
        {
            var pieceEnd = lineEnd;

            if (index < clauses.Count &&
                clauses[index].Start <= cursor && cursor < clauses[index].End)
            {
                pieceEnd = Math.Min(lineEnd, clauses[index].End);
            }
            else if (index < clauses.Count && clauses[index].Start > cursor)
            {
                // 子句之间的空白/被丢弃的纯标点：照常显示，但不参与高亮
                pieceEnd = Math.Min(lineEnd, clauses[index].Start);
            }

            if (pieceEnd <= cursor)
            {
                index++;
                continue;
            }

            var run = new Run(lineText.Substring(cursor - view.Start, pieceEnd - cursor))
            {
                Foreground = NormalForeground,
            };

            element.Inlines.Add(run);
            _pieces.Add(new Piece(run, cursor, pieceEnd, element, view.Index));
            cursor = pieceEnd;

            while (index < clauses.Count && clauses[index].End <= cursor)
            {
                index++;
            }
        }

        clauseIndex = index;
    }

    /// <summary>把高亮换到指定子句：只改这一句对应的 Run，其余恢复默认色。</summary>
    private void SetActiveClause(int index)
    {
        if (index == _activeClause)
        {
            return;
        }

        foreach (var piece in _activePieces)
        {
            piece.Run.Background = Brushes.Transparent;
            piece.Run.Foreground = NormalForeground;
            piece.Line.Background = Brushes.Transparent;
        }

        _activePieces.Clear();
        _activeLines.Clear();
        _activeClause = index;

        if (index < 0 || index >= _clauses.Count)
        {
            return;
        }

        var clause = _clauses[index];
        TextBlock? firstLine = null;

        foreach (var piece in _pieces)
        {
            if (piece.Start < clause.Start || piece.Start >= clause.End)
            {
                continue;
            }

            piece.Run.Background = ActiveBackground;
            piece.Run.Foreground = ActiveForeground;
            _activePieces.Add(piece);
            _activeLines.Add(piece.LineIndex);
            firstLine ??= piece.Line;
        }

        // 用户刚手动滚过就不抢滚动条；跨行子句滚到它的第一行
        if (firstLine is not null && Environment.TickCount64 - _lastUserScrollAt > 3000)
        {
            firstLine.BringIntoView();
        }
    }

    /// <summary>粒子球样式每帧要刷新的东西：音频电平 + 球下方那行字幕。</summary>
    private void RenderBall()
    {
        if (!_enabled)
        {
            BallView.SetLevel(0);
            SetBallSubtitle("已关闭", SubtitleDim);
            return;
        }

        var state = _reader.GetState();

        if (state.CharCount == 0)
        {
            BallView.SetLevel(0);
            SetBallSubtitle("复制文本后自动朗读", SubtitleDim);
            return;
        }

        BallView.SetLevel(state.Level);

        var clauses = state.Clauses;
        var index = ClauseMap.IndexOf(clauses, state.CharIndex);
        if (index < 0 || index >= clauses.Count)
        {
            SetBallSubtitle("", SubtitleDim);
            return;
        }

        var clause = clauses[index];
        var text = state.Text.Substring(clause.Start, clause.Length)
            .Replace('\r', ' ').Replace('\n', ' ').Trim();
        // 句尾/句首的标点会让居中字幕看起来偏左（标点占位但字形偏在一侧），
        // 悬浮球只有一行字幕，直接把两端标点去掉再居中。
        text = TrimSubtitlePunctuation(text);

        // 子句偏长时取一个跟着朗读位置滑动的窗口，读到哪里就显示到哪里
        const int WindowChars = 24;
        if (text.Length > WindowChars)
        {
            var offset = Math.Clamp(state.CharIndex - clause.Start, 0, text.Length - 1);
            var start = Math.Clamp(offset - WindowChars / 2, 0, text.Length - WindowChars);
            var piece = text.Substring(start, WindowChars);
            text = (start > 0 ? "…" : "") + piece + (start + WindowChars < text.Length ? "…" : "");
        }

        var brush = state.Status switch
        {
            ReadStatus.Paused => SubtitlePaused,
            ReadStatus.Failed => SubtitleFailed,
            ReadStatus.Preparing => SubtitleDim,
            _ => SubtitleNormal,
        };

        SetBallSubtitle(text, brush);
    }

    /// <summary>去掉字幕两端的标点：居中显示时标点会让字形整体偏向一侧。</summary>
    private static string TrimSubtitlePunctuation(string text)
    {
        var trimmed = text.Trim(SubtitleEdgeTrim);
        return trimmed.Length == 0 ? text : trimmed;
    }

    private void ResetBallSubtitle()
    {
        _ballSubtitleText = "\u0000";
        _ballSubtitleBrush = null!;
    }

    private void SetBallSubtitle(string text, Brush brush)
    {
        if (_ballSubtitleText != text)
        {
            _ballSubtitleText = text;
            BallSubtitle.Text = text;
        }

        if (!ReferenceEquals(_ballSubtitleBrush, brush))
        {
            _ballSubtitleBrush = brush;
            BallSubtitle.Foreground = brush;
        }
    }

    private void OnBallMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (!_ballMode || e.ChangedButton != MouseButton.Left)
        {
            return;
        }

        _ballDragging = true;
        _ballDragStartScreen = PointToScreen(e.GetPosition(this));
        _ballDragStartWindow = new Point(Left, Top);
        BallPanel.CaptureMouse();
        e.Handled = true;
    }

    private void OnBallMouseMove(object sender, MouseEventArgs e)
    {
        if (!_ballDragging)
        {
            return;
        }

        var current = PointToScreen(e.GetPosition(this));
        var dpi = VisualTreeHelper.GetDpi(this);
        Left = _ballDragStartWindow.X + (current.X - _ballDragStartScreen.X) / dpi.DpiScaleX;
        Top = _ballDragStartWindow.Y + (current.Y - _ballDragStartScreen.Y) / dpi.DpiScaleY;
    }

    private void OnBallMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_ballDragging)
        {
            return;
        }

        _ballDragging = false;
        BallPanel.ReleaseMouseCapture();

        _settings.BoardX = (int)Math.Round(Left);
        _settings.BoardY = (int)Math.Round(Top);
        _ = SettingsStore.Save(_settings);
    }

    private void OnHeaderMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left)
        {
            return;
        }

        _dragging = true;
        _dragStartScreen = PointToScreen(e.GetPosition(this));
        _dragStartWindow = new Point(Left, Top);
        Header.CaptureMouse();
        e.Handled = true;
    }

    private void OnHeaderMouseMove(object sender, MouseEventArgs e)
    {
        if (!_dragging)
        {
            return;
        }

        var current = PointToScreen(e.GetPosition(this));
        var dpi = VisualTreeHelper.GetDpi(this);
        Left = _dragStartWindow.X + (current.X - _dragStartScreen.X) / dpi.DpiScaleX;
        Top = _dragStartWindow.Y + (current.Y - _dragStartScreen.Y) / dpi.DpiScaleY;
    }

    private void OnHeaderMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_dragging)
        {
            return;
        }

        _dragging = false;
        Header.ReleaseMouseCapture();

        _settings.BoardX = (int)Math.Round(Left);
        _settings.BoardY = (int)Math.Round(Top);
        _ = SettingsStore.Save(_settings);
    }

    private void RestorePosition()
    {
        var area = SystemParameters.WorkArea;

        var hasSaved = _settings.BoardX != int.MinValue && _settings.BoardY != int.MinValue;
        var left = hasSaved ? _settings.BoardX : area.Right - Width - 24;
        var top = hasSaved ? _settings.BoardY : area.Bottom - Height - 24;

        if (!IsOnScreen(left, top))
        {
            left = area.Right - Width - 24;
            top = area.Bottom - Height - 24;
        }

        Left = left;
        Top = top;

        // 换到更小的屏幕、或分辨率变低之后，保证整块板子仍在桌面内
        ClampToVirtualScreen();
    }

    /// <summary>把窗口夹回虚拟桌面范围（多屏时以整个虚拟桌面为准）。</summary>
    private void ClampToVirtualScreen()
    {
        var virtualLeft = SystemParameters.VirtualScreenLeft;
        var virtualTop = SystemParameters.VirtualScreenTop;
        var virtualRight = virtualLeft + SystemParameters.VirtualScreenWidth;
        var virtualBottom = virtualTop + SystemParameters.VirtualScreenHeight;

        var width = ActualWidth > 0 ? ActualWidth : Width;
        var height = ActualHeight > 0 ? ActualHeight : Height;

        Left = Math.Clamp(Left, virtualLeft, Math.Max(virtualLeft, virtualRight - width));
        Top = Math.Clamp(Top, virtualTop, Math.Max(virtualTop, virtualBottom - height));
    }

    private static bool IsOnScreen(double left, double top)
    {
        var virtualLeft = SystemParameters.VirtualScreenLeft;
        var virtualTop = SystemParameters.VirtualScreenTop;
        var virtualRight = virtualLeft + SystemParameters.VirtualScreenWidth;
        var virtualBottom = virtualTop + SystemParameters.VirtualScreenHeight;

        // 至少要留出 80×80 在虚拟桌面内，否则当作无效位置。
        // 注意不能把负坐标直接判无效：主屏左侧/上方的副屏就是负坐标。
        return left + 80 <= virtualRight && top + 80 <= virtualBottom &&
               left >= virtualLeft - 40 && top >= virtualTop - 40;
    }

    private static Brush Freeze(SolidColorBrush brush)
    {
        brush.Freeze();
        return brush;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);
}
