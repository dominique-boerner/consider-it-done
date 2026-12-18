using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Media;

namespace ConsiderItDone.Meerkat.Views;

/// <summary>
/// A rounded frame whose edge carries a light, from violet over the accent to teal, with a glow
/// inside around it. At rest the light sits in the lower right corner; while
/// <see cref="IsSpinning"/> it runs clockwise round the edge, so one sees that something happens.
/// It gets up to speed gently and, once the spinning ends, runs on into its corner and slows down there.
/// </summary>
public sealed class GlowFrame : Decorator
{
    /// <summary>How fast the light runs along the edge, in pixels a second: a wide field takes longer to go round, but the light looks the same.</summary>
    public const double Pace = 900;

    /// <summary>How long the light takes from rest to its pace.</summary>
    public static readonly TimeSpan SpeedUp = TimeSpan.FromSeconds(0.4);

    /// <summary>How long the light takes from its pace to rest.</summary>
    public static readonly TimeSpan SlowDown = TimeSpan.FromSeconds(0.7);

    // A frame that comes late, as after a stall, would make the light leap.
    private static readonly TimeSpan LongestStep = TimeSpan.FromSeconds(0.1);

    // Picked to read on the dark and on the light look alike; the accent between them is the theme's.
    private static readonly Color Violet = Color.Parse("#8B5CF6");
    private static readonly Color Teal = Color.Parse("#14B8A6");

    public static readonly StyledProperty<double> RadiusProperty = AvaloniaProperty.Register<GlowFrame, double>(nameof(Radius), 16);
    public static readonly StyledProperty<IBrush?> SurfaceProperty = AvaloniaProperty.Register<GlowFrame, IBrush?>(nameof(Surface));
    public static readonly StyledProperty<IBrush?> EdgeProperty = AvaloniaProperty.Register<GlowFrame, IBrush?>(nameof(Edge));

    /// <summary>The middle of the light. Only its color counts.</summary>
    public static readonly StyledProperty<IBrush?> AccentProperty = AvaloniaProperty.Register<GlowFrame, IBrush?>(nameof(Accent));

    /// <summary>Brighter while what lies in the frame is being worked in, such as a field with the focus.</summary>
    public static readonly StyledProperty<bool> IsLitProperty = AvaloniaProperty.Register<GlowFrame, bool>(nameof(IsLit));

    public static readonly StyledProperty<bool> IsSpinningProperty = AvaloniaProperty.Register<GlowFrame, bool>(nameof(IsSpinning));

    /// <summary>How far round the edge the light has run from its corner: 0 at rest, up to 1 for once round.</summary>
    public static readonly StyledProperty<double> ProgressProperty = AvaloniaProperty.Register<GlowFrame, double>(nameof(Progress));

    // How strongly the light shines; it fades from one strength to the next rather than jumping.
    private static readonly StyledProperty<double> StrengthProperty = AvaloniaProperty.Register<GlowFrame, double>("Strength", RestStrength);

    private const double RestStrength = 0.7;

    private Motion _motion = Motion.Still;
    private TimeSpan? _lastFrame;
    private bool _frameAsked;

    static GlowFrame() => AffectsRender<GlowFrame>(RadiusProperty, SurfaceProperty, EdgeProperty, AccentProperty, StrengthProperty, ProgressProperty);

    public GlowFrame()
    {
        Transitions = new Transitions
        {
            new DoubleTransition { Property = StrengthProperty, Duration = TimeSpan.FromMilliseconds(250), Easing = new CubicEaseOut() },
        };
    }

    public double Radius
    {
        get => GetValue(RadiusProperty);
        set => SetValue(RadiusProperty, value);
    }

    public IBrush? Surface
    {
        get => GetValue(SurfaceProperty);
        set => SetValue(SurfaceProperty, value);
    }

    public IBrush? Edge
    {
        get => GetValue(EdgeProperty);
        set => SetValue(EdgeProperty, value);
    }

    public IBrush? Accent
    {
        get => GetValue(AccentProperty);
        set => SetValue(AccentProperty, value);
    }

    public bool IsLit
    {
        get => GetValue(IsLitProperty);
        set => SetValue(IsLitProperty, value);
    }

    public bool IsSpinning
    {
        get => GetValue(IsSpinningProperty);
        set => SetValue(IsSpinningProperty, value);
    }

    public double Progress
    {
        get => GetValue(ProgressProperty);
        set => SetValue(ProgressProperty, value);
    }

    /// <summary>
    /// Where the light is, in rounds from its corner; how fast it goes, in rounds a second; and,
    /// once the spinning has ended, the round at whose end it comes to rest.
    /// </summary>
    public readonly record struct Motion(double Position, double Speed, double? Rest = null)
    {
        public static readonly Motion Still = new(0, 0);
    }

    /// <summary>
    /// Moves the light on by one frame. While it spins it gets up to the pace of once round in
    /// <paramref name="round"/>; after that it keeps going until it can just slow down into its
    /// corner, and stops there. It never runs back.
    /// </summary>
    public static Motion Step(Motion motion, bool spinning, TimeSpan elapsed, TimeSpan round)
    {
        if (!spinning && motion == Motion.Still) return Motion.Still;

        var pace = 1 / round.TotalSeconds;
        var gain = pace / SpeedUp.TotalSeconds;
        var loss = pace / SlowDown.TotalSeconds;
        var seconds = elapsed.TotalSeconds;
        var (position, speed, rest) = motion;

        // Where it comes to rest is the next corner it can still slow down into from its full pace.
        rest = spinning ? null : rest ?? Math.Ceiling(position + (pace * pace / (2 * loss)));

        speed = rest is { } corner && corner - position <= speed * speed / (2 * loss)
            ? Math.Sqrt(2 * loss * (corner - position))
            : Math.Min(pace, speed + (gain * seconds));
        position += speed * seconds;

        return rest is { } end && end - position < 1e-4 ? Motion.Still : new Motion(position, speed, rest);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != IsSpinningProperty && change.Property != IsLitProperty) return;

        SetValue(StrengthProperty, IsSpinning ? 1 : IsLit ? 0.9 : RestStrength);
        if (change.Property != IsSpinningProperty) return;

        // Nobody watches a light come to rest off the screen, as when the field gives way to the run it started.
        if (!IsSpinning && !IsEffectivelyVisible) ComeToRest();
        else NextFrame();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (IsSpinning || _motion != Motion.Still) NextFrame();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _frameAsked = false;
        _lastFrame = null;
    }

    // Asked for anew with every frame; off the screen there is no top level to ask, and the moving ends by itself.
    private void NextFrame()
    {
        if (_frameAsked || TopLevel.GetTopLevel(this) is not { } top) return;
        _frameAsked = true;
        top.RequestAnimationFrame(OnFrame);
    }

    private void OnFrame(TimeSpan time)
    {
        _frameAsked = false;
        var elapsed = _lastFrame is { } last ? TimeSpan.FromTicks(Math.Clamp((time - last).Ticks, 0, LongestStep.Ticks)) : TimeSpan.Zero;
        _lastFrame = time;
        if (!IsSpinning && !IsEffectivelyVisible)
        {
            ComeToRest();
            return;
        }

        var track = new Track(new Rect(Bounds.Size).Deflate(0.5));
        _motion = Step(_motion, IsSpinning, elapsed, TimeSpan.FromSeconds(Math.Max(track.Length, 1) / Pace));
        Progress = _motion.Position % 1;
        if (IsSpinning || _motion != Motion.Still) NextFrame();
        else _lastFrame = null;
    }

    private void ComeToRest()
    {
        _motion = Motion.Still;
        _lastFrame = null;
        Progress = 0;
    }

    public override void Render(DrawingContext context)
    {
        var bounds = new Rect(Bounds.Size).Deflate(0.5);
        if (bounds.Width <= 0 || bounds.Height <= 0) return;

        var shape = new RoundedRect(bounds, Radius);
        var strength = GetValue(StrengthProperty);
        var accent = (Accent as ISolidColorBrush)?.Color ?? Violet;

        var track = new Track(bounds);
        var (light, ahead) = track.At(track.Rest + (Progress * track.Length));
        var reach = Math.Max(bounds.Height, 0.3 * bounds.Width);

        if (Surface is { } surface) context.DrawRectangle(surface, null, shape);

        // The glow inside spreads from the light, wider than high, and is cut off at the frame.
        var glow = new RadialGradientBrush
        {
            Center = Absolute(light),
            GradientOrigin = Absolute(light),
            RadiusX = new RelativeScalar(0.6 * bounds.Width, RelativeUnit.Absolute),
            RadiusY = new RelativeScalar(1.4 * bounds.Height, RelativeUnit.Absolute),
            GradientStops =
            {
                new GradientStop(Faded(Violet, 0.16 * strength), 0),
                new GradientStop(Faded(accent, 0.06 * strength), 0.45),
                new GradientStop(Faded(accent, 0), 1),
            },
        };
        using (context.PushClip(shape))
        {
            context.DrawRectangle(glow, null, shape);
        }

        if (Edge is { } edge) context.DrawRectangle(null, new Pen(edge, 1), shape);

        // Along the edge the light turns from violet behind it to teal ahead of it, and fades with the distance from it.
        // The colors lie along the way it goes, so they swing round a corner with it.
        var colors = new LinearGradientBrush
        {
            StartPoint = Absolute(light - (ahead * 0.6 * reach)),
            EndPoint = Absolute(light + (ahead * 0.6 * reach)),
            GradientStops =
            {
                new GradientStop(Violet, 0),
                new GradientStop(accent, 0.5),
                new GradientStop(Teal, 1),
            },
        };
        var fade = new RadialGradientBrush
        {
            Center = Absolute(light),
            GradientOrigin = Absolute(light),
            RadiusX = new RelativeScalar(reach, RelativeUnit.Absolute),
            RadiusY = new RelativeScalar(reach, RelativeUnit.Absolute),
            GradientStops =
            {
                new GradientStop(Faded(Colors.Black, strength), 0),
                new GradientStop(Faded(Colors.Black, 0.7 * strength), 0.5),
                new GradientStop(Faded(Colors.Black, 0), 1),
            },
        };
        using (context.PushOpacityMask(fade, new Rect(Bounds.Size)))
        {
            context.DrawRectangle(null, new Pen(colors, 1.5), shape);
        }
    }

    private static RelativePoint Absolute(Point point) => new(point, RelativeUnit.Absolute);

    private static Color Faded(Color color, double alpha) => Color.FromArgb((byte)Math.Round(Math.Clamp(alpha, 0, 1) * 255), color.R, color.G, color.B);

    /// <summary>
    /// The way the light goes: clockwise round the edge from the top left, with corners rounded so
    /// wide that it takes them in a curve. It only needs to be near the edge, not on it.
    /// </summary>
    private readonly struct Track
    {
        private readonly Rect _bounds;
        private readonly double _radius;
        private readonly double _across;
        private readonly double _down;
        private readonly double _corner;

        public Track(Rect bounds)
        {
            _bounds = bounds;
            _radius = Math.Min(bounds.Width, bounds.Height) / 2;
            _across = bounds.Width - (2 * _radius);
            _down = bounds.Height - (2 * _radius);
            _corner = Math.PI * _radius / 2;
            Length = (2 * (_across + _down)) + (4 * _corner);
        }

        public double Length { get; }

        /// <summary>How far along the way the middle of the lower right corner lies, where the light rests.</summary>
        public double Rest => _across + _corner + _down + (_corner / 2);

        /// <summary>The point a distance along the way, and the direction it goes on in there.</summary>
        public (Point At, Vector Ahead) At(double distance)
        {
            var (left, top, right, bottom, radius) = (_bounds.Left, _bounds.Top, _bounds.Right, _bounds.Bottom, _radius);
            var along = ((distance % Length) + Length) % Length;
            if (along < _across) return (new Point(left + radius + along, top), new Vector(1, 0));
            along -= _across;
            if (along < _corner) return Bend(new Point(right - radius, top + radius), -Math.PI / 2, along);
            along -= _corner;
            if (along < _down) return (new Point(right, top + radius + along), new Vector(0, 1));
            along -= _down;
            if (along < _corner) return Bend(new Point(right - radius, bottom - radius), 0, along);
            along -= _corner;
            if (along < _across) return (new Point(right - radius - along, bottom), new Vector(-1, 0));
            along -= _across;
            if (along < _corner) return Bend(new Point(left + radius, bottom - radius), Math.PI / 2, along);
            along -= _corner;
            if (along < _down) return (new Point(left, bottom - radius - along), new Vector(0, -1));
            along -= _down;
            return Bend(new Point(left + radius, top + radius), Math.PI, Math.Min(along, _corner));
        }

        private (Point, Vector) Bend(Point center, double from, double along)
        {
            var angle = from + (along / _radius);
            return (center + (new Vector(Math.Cos(angle), Math.Sin(angle)) * _radius), new Vector(-Math.Sin(angle), Math.Cos(angle)));
        }
    }
}
