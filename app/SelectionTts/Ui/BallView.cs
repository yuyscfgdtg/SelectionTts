using System.Windows;
using System.Windows.Media;
using Brush = System.Windows.Media.Brush;
using Color = System.Windows.Media.Color;
using Pen = System.Windows.Media.Pen;
using Point = System.Windows.Point;

namespace SelectionTts.Ui;

/// <summary>
/// 粒子悬浮球：一组球面分布的粒子 + 核心光晕，由音频电平驱动向外振动。
///
/// 直接用 DrawingContext 画（不建可视化树），每帧重绘一百多个粒子也很轻。
/// 电平为 0（暂停/空闲）时只剩缓慢旋转和轻微呼吸，看起来像悬浮着。
/// </summary>
public sealed class BallView : FrameworkElement
{
    private const int ParticleCount = 220;

    /// <summary>核心光晕：中心淡青蓝、向外透明，套在椭圆上按相对尺寸映射。</summary>
    private static readonly Brush GlowBrush = MakeGlowBrush();

    private sealed class Particle
    {
        public double X, Y, Z;   // 单位球面坐标
        public double Size;      // 基础半径（DIP）
        public double Phase;     // 振动相位偏移
        public double Speed;     // 振动速度
        public bool Light;       // 是否用亮色
    }

    private readonly Particle[] _particles = new Particle[ParticleCount];

    /// <summary>按透明度分档的冰冻画刷：粒子直接选对应档位画，不用每帧 PushOpacity（少状态切换、省 CPU）。</summary>
    private readonly Brush[][] _particleBrushes;

    private const int AlphaBuckets = 12;

    private double _lastPaintTime = -1;

    private double _time;
    private double _lastFrameTime = -1;
    private float _targetLevel;
    private float _level;
    private bool _running;

    public BallView()
    {
        _particleBrushes = BuildParticleBrushes();

        var rng = new Random(20261230);

        for (var i = 0; i < ParticleCount; i++)
        {
            // Fibonacci 球面分布：均匀铺满，不会两极扎堆
            var y = 1 - (i + 0.5) * 2.0 / ParticleCount;
            var ring = Math.Sqrt(Math.Max(0, 1 - y * y));
            var phi = i * 2.399963229728653;

            _particles[i] = new Particle
            {
                X = Math.Cos(phi) * ring,
                Y = y,
                Z = Math.Sin(phi) * ring,
                Size = 0.95 + rng.NextDouble() * 1.25,
                Phase = rng.NextDouble() * Math.PI * 2,
                Speed = 7 + rng.NextDouble() * 7,
                Light = rng.NextDouble() < 0.26,
            };
        }

        Loaded += (_, _) => Start();
        Unloaded += (_, _) => Stop();
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible)
            {
                Start();
            }
            else
            {
                Stop();
            }
        };
    }

    /// <summary>音频电平（0..1），每帧由窗口喂进来。</summary>
    public void SetLevel(float level) => _targetLevel = Math.Clamp(level, 0f, 1f);

    private void Start()
    {
        if (_running || !IsVisible)
        {
            return;
        }

        _running = true;
        _lastFrameTime = -1;
        CompositionTarget.Rendering += OnFrame;
    }

    private void Stop()
    {
        if (!_running)
        {
            return;
        }

        _running = false;
        CompositionTarget.Rendering -= OnFrame;
    }

    private void OnFrame(object? sender, EventArgs e)
    {
        var now = e is RenderingEventArgs args
            ? args.RenderingTime.TotalSeconds
            : Environment.TickCount64 / 1000.0;

        if (_lastFrameTime < 0)
        {
            _lastFrameTime = now;
        }

        var dt = Math.Clamp(now - _lastFrameTime, 0, 0.1);
        _lastFrameTime = now;
        _time += dt;

        // 起音快、落音慢：粒子不会被每个音节抖得一跳一跳
        var rate = _targetLevel > _level ? 26f : 7f;
        _level += (_targetLevel - _level) * Math.Min(1f, (float)dt * rate);

        // 最多 40 帧/秒：高刷屏上别把软件渲染的透明窗口当成烤机工具
        if (_lastPaintTime >= 0 && now - _lastPaintTime < 1.0 / 40)
        {
            return;
        }

        _lastPaintTime = now;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        var width = ActualWidth;
        var height = ActualHeight;
        if (width <= 4 || height <= 4)
        {
            return;
        }

        var cx = width / 2;
        var baseRadius = Math.Min(width, height) * 0.25;

        // 球体本身不随音频变大；空闲时只有极轻的呼吸
        var radius = baseRadius * (1 + 0.02 * Math.Sin(_time * 1.6));
        var level = _level;
        var cy = height - radius - 10; // 球底离底部约留半个字幕高度，贴紧下方字幕
        if (cy < radius)
        {
            cy = Math.Max(radius, height / 2);
        }

        var center = new Point(cx, cy);

        // 核心光晕：只随电平稍微亮一点，不把光铺到字幕上
        var glowRadius = radius * (1.15 + level * 0.25);
        dc.PushOpacity(0.18 + level * 0.40, null);
        dc.DrawEllipse(GlowBrush, null, center, glowRadius, glowRadius);
        dc.Pop();

        // 球面旋转（逆时针）+ 轻微俯视倾斜；转速不受音频影响
        var angle = -_time * 0.42;
        var cosA = Math.Cos(angle);
        var sinA = Math.Sin(angle);
        const double tilt = 0.32;
        var cosT = Math.Cos(tilt);
        var sinT = Math.Sin(tilt);

        foreach (var p in _particles)
        {
            // 绕 Y 轴转（逆时针）
            var x1 = p.X * cosA - p.Z * sinA;
            var z1 = p.X * sinA + p.Z * cosA;
            // 绕 X 轴微微倾斜
            var y2 = p.Y * cosT - z1 * sinT;
            var z2 = p.Y * sinT + z1 * cosT;

            var depth = (z2 + 1) / 2; // 0 = 背面，1 = 正面

            // 音频驱动：每个粒子沿径向不规则地扩张/收缩，相位速度各不相同
            var vibration = 1 + level * (0.04 + 0.065 * Math.Sin(p.Phase + _time * p.Speed));
            var scatter = level * 0.028 * Math.Sin(p.Phase * 1.7 + _time * 2.3);

            var perspective = 0.74 + 0.26 * depth;
            var px = cx + x1 * radius * (vibration + scatter) * perspective;
            var py = cy + y2 * radius * (vibration + scatter) * perspective;

            var dotRadius = p.Size * (0.55 + 0.95 * depth) * (1 + level * 0.2);
            var alpha = Math.Clamp((0.16 + 0.74 * depth) * (0.86 + level * 0.14), 0, 1);

            var hue = p.Light ? (depth > 0.6 ? 2 : 1) : 0;
            var bucket = Math.Min(AlphaBuckets - 1, (int)(alpha * AlphaBuckets));
            var brush = _particleBrushes[hue][bucket];

            dc.DrawEllipse(brush, null, new Point(px, py), dotRadius, dotRadius);
        }
    }

    private static Brush[][] BuildParticleBrushes()
    {
        // [色系 0=主青蓝 1=亮青 2=白][透明度档 0..11]
        var colors = new[]
        {
            Color.FromRgb(0x38, 0xBD, 0xF8),
            Color.FromRgb(0xA5, 0xF3, 0xFC),
            Color.FromRgb(0xFF, 0xFF, 0xFF),
        };

        var result = new Brush[colors.Length][];

        for (var hue = 0; hue < colors.Length; hue++)
        {
            result[hue] = new Brush[AlphaBuckets];

            for (var bucket = 0; bucket < AlphaBuckets; bucket++)
            {
                var alpha = (byte)Math.Round(255 * (bucket + 0.5) / AlphaBuckets);
                var brush = new SolidColorBrush(Color.FromArgb(alpha, colors[hue].R, colors[hue].G, colors[hue].B));
                brush.Freeze();
                result[hue][bucket] = brush;
            }
        }

        return result;
    }

    private static Brush Freeze(SolidColorBrush brush)
    {
        brush.Freeze();
        return brush;
    }

    private static Brush MakeGlowBrush()
    {
        var brush = new RadialGradientBrush(
            Color.FromArgb(0xF0, 0x38, 0xBD, 0xF8),
            Color.FromArgb(0x00, 0x38, 0xBD, 0xF8))
        {
            GradientStops =
            {
                new GradientStop(Color.FromArgb(0xF0, 0x38, 0xBD, 0xF8), 0),
                new GradientStop(Color.FromArgb(0x66, 0x38, 0xBD, 0xF8), 0.34),
                new GradientStop(Color.FromArgb(0x00, 0x38, 0xBD, 0xF8), 1),
            },
        };
        brush.Freeze();
        return brush;
    }
}
