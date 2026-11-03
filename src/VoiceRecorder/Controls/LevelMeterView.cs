using System.Globalization;
using System.Windows;
using System.Windows.Media;
using VoiceRecorder.Audio;
using VoiceRecorder.Recording;

namespace VoiceRecorder.App.Controls;

/// <summary>
/// A peak level meter, one bar per channel, in dBFS from -60 to 0, with a peak-hold mark.
/// Green below -12 dB, amber to -3 dB, red above. Bars rise instantly and fall at a fixed rate, the
/// way hardware meters do, so a brief peak is visible long enough to see.
/// </summary>
/// <remarks>
/// Drawn every frame while active, so nothing that doesn't change is rebuilt per frame: the theme
/// brushes are resource references (WPF updates them when the theme changes), and the scale's
/// labels and the hold mark's pen are cached until a brush or the DPI changes.
/// </remarks>
public sealed class LevelMeterView : FrameworkElement
{
    private const float FloorDb = -60f;
    private const float FallDbPerSecond = 26f;
    private const double HoldSeconds = 1.5;
    private static readonly float[] Ticks = [-48, -36, -24, -12, -6, -3, 0];

    public static readonly DependencyProperty SourceProperty = DependencyProperty.Register(
        nameof(Source), typeof(Recorder), typeof(LevelMeterView), new PropertyMetadata(null));

    public static readonly DependencyProperty IsActiveProperty = DependencyProperty.Register(
        nameof(IsActive), typeof(bool), typeof(LevelMeterView), new PropertyMetadata(false, (d, _) => ((LevelMeterView)d).Wake()));

    public static readonly DependencyProperty ChannelsProperty = DependencyProperty.Register(
        nameof(Channels), typeof(int), typeof(LevelMeterView), new FrameworkPropertyMetadata(1, FrameworkPropertyMetadataOptions.AffectsRender));

    private static readonly DependencyProperty TrackBrushProperty = ThemeBrush("TrackBrush", Brushes.WhiteSmoke);
    private static readonly DependencyProperty TextBrushProperty = ThemeBrush("TextBrush", Brushes.Gray);
    private static readonly DependencyProperty GreenBrushProperty = ThemeBrush("GreenBrush", Brushes.Green);
    private static readonly DependencyProperty AmberBrushProperty = ThemeBrush("AmberBrush", Brushes.Orange);
    private static readonly DependencyProperty RedBrushProperty = ThemeBrush("RedBrush", Brushes.Red);
    private static readonly DependencyProperty HoldBrushProperty = ThemeBrush("HoldBrush", Brushes.Black);

    private static DependencyProperty ThemeBrush(string name, Brush fallback) => DependencyProperty.Register(
        name, typeof(Brush), typeof(LevelMeterView),
        new FrameworkPropertyMetadata(fallback, FrameworkPropertyMetadataOptions.AffectsRender, (d, _) => ((LevelMeterView)d).ClearCache()));

    private float[] _level = [FloorDb];
    private float[] _hold = [FloorDb];
    private double[] _holdAge = [0];
    private TimeSpan _last;
    private bool _rendering;
    private FormattedText[]? _tickLabels;
    private FormattedText[]? _channelLabels;
    private Pen? _holdPen;

    public LevelMeterView()
    {
        SetResourceReference(TrackBrushProperty, "ControlFillColorSecondaryBrush");
        SetResourceReference(TextBrushProperty, "TextFillColorTertiaryBrush");
        SetResourceReference(GreenBrushProperty, "SystemFillColorSuccessBrush");
        SetResourceReference(AmberBrushProperty, "SystemFillColorCautionBrush");
        SetResourceReference(RedBrushProperty, "SystemFillColorCriticalBrush");
        SetResourceReference(HoldBrushProperty, "TextFillColorPrimaryBrush");
        Loaded += (_, _) => Wake();
        Unloaded += (_, _) => Sleep();
    }

    public Recorder? Source
    {
        get => (Recorder?)GetValue(SourceProperty);
        set => SetValue(SourceProperty, value);
    }

    public bool IsActive
    {
        get => (bool)GetValue(IsActiveProperty);
        set => SetValue(IsActiveProperty, value);
    }

    /// <summary>Bars to draw while idle; while active the audio's own channel count wins.</summary>
    public int Channels
    {
        get => (int)GetValue(ChannelsProperty);
        set => SetValue(ChannelsProperty, value);
    }

    private Brush Theme(DependencyProperty p) => (Brush)GetValue(p);

    private void ClearCache()
    {
        _tickLabels = null;
        _channelLabels = null;
        _holdPen = null;
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        ClearCache();
        base.OnDpiChanged(oldDpi, newDpi);
    }

    private void Wake()
    {
        if (_rendering || !IsLoaded) return;
        _rendering = true;
        _last = TimeSpan.Zero;
        CompositionTarget.Rendering += OnFrame;
    }

    private void Sleep()
    {
        if (!_rendering) return;
        _rendering = false;
        CompositionTarget.Rendering -= OnFrame;
    }

    private void OnFrame(object? sender, EventArgs e)
    {
        var now = ((RenderingEventArgs)e).RenderingTime;
        var dt = _last == TimeSpan.Zero ? 1 / 60.0 : Math.Clamp((now - _last).TotalSeconds, 0, 0.25);
        _last = now;
        if (dt == 0) return; // the same frame reported twice

        var peaks = IsActive && Source is { } s ? s.TakePeaks() : [];
        var channels = peaks.Length > 0 ? peaks.Length : Math.Max(1, Channels);
        if (_level.Length != channels)
        {
            _level = Enumerable.Repeat(FloorDb, channels).ToArray();
            _hold = Enumerable.Repeat(FloorDb, channels).ToArray();
            _holdAge = new double[channels];
        }

        var moving = false;
        for (var c = 0; c < channels; c++)
        {
            var db = c < peaks.Length ? LevelMeter.ToDbfs(peaks[c], FloorDb) : FloorDb;
            _level[c] = Math.Max(db, _level[c] - (float)(FallDbPerSecond * dt));
            if (_level[c] >= _hold[c])
            {
                _hold[c] = _level[c];
                _holdAge[c] = 0;
            }
            else if ((_holdAge[c] += dt) > HoldSeconds)
            {
                _hold[c] = Math.Max(_level[c], _hold[c] - (float)(FallDbPerSecond * dt));
            }
            if (_level[c] > FloorDb || _hold[c] > FloorDb) moving = true;
        }
        InvalidateVisual();
        if (!IsActive && !moving) Sleep();
    }

    protected override void OnRender(DrawingContext dc)
    {
        var w = ActualWidth;
        var h = ActualHeight;
        if (w <= 0 || h <= 0) return;
        var text = Theme(TextBrushProperty);
        _tickLabels ??= Ticks.Select(t => Label(t == 0 ? "0" : t.ToString(CultureInfo.InvariantCulture), 9, text)).ToArray();
        _channelLabels ??= [Label("L", 10, text), Label("R", 10, text)];
        _holdPen ??= Frozen(new Pen(Theme(HoldBrushProperty), 2));
        var track = Theme(TrackBrushProperty);
        var green = Theme(GreenBrushProperty);
        var amber = Theme(AmberBrushProperty);
        var red = Theme(RedBrushProperty);

        const double scaleHeight = 14, gap = 3, labelWidth = 12;
        var channels = _level.Length;
        var barArea = h - scaleHeight;
        var barH = Math.Max(2, (barArea - gap * (channels - 1)) / channels);
        var left = channels > 1 ? labelWidth : 0;
        var width = Math.Max(0, w - left);
        double X(float db) => left + width * (Math.Clamp(db, FloorDb, 0) - FloorDb) / -FloorDb;

        for (var c = 0; c < channels; c++)
        {
            var y = c * (barH + gap);
            if (channels > 1 && c < 2) dc.DrawText(_channelLabels[c], new Point(0, y + (barH - 12) / 2));
            dc.DrawRoundedRectangle(track, null, new Rect(left, y, width, barH), 2, 2);
            var level = _level[c];
            // Three zones, each drawn up to the level.
            Segment(dc, green, FloorDb, -12, level, y, barH, X);
            Segment(dc, amber, -12, -3, level, y, barH, X);
            Segment(dc, red, -3, 0, level, y, barH, X);
            if (_hold[c] > FloorDb + 0.5f)
            {
                var hx = X(_hold[c]);
                dc.DrawLine(_holdPen, new Point(hx, y), new Point(hx, y + barH));
            }
        }

        for (var i = 0; i < Ticks.Length; i++)
        {
            var ft = _tickLabels[i];
            var x = Math.Clamp(X(Ticks[i]) - ft.Width / 2, left, w - ft.Width);
            dc.DrawText(ft, new Point(x, barArea + 1));
        }
    }

    private static void Segment(DrawingContext dc, Brush brush, float from, float to, float level, double y, double barH, Func<float, double> x)
    {
        if (level <= from) return;
        var x0 = x(from);
        var x1 = x(Math.Min(level, to));
        if (x1 > x0) dc.DrawRectangle(brush, null, new Rect(x0, y, x1 - x0, barH));
    }

    private static Pen Frozen(Pen pen)
    {
        if (pen.CanFreeze) pen.Freeze();
        return pen;
    }

    private FormattedText Label(string s, double size, Brush brush) => new(s, CultureInfo.CurrentUICulture,
        FlowDirection.LeftToRight, new Typeface("Segoe UI"), size, brush, VisualTreeHelper.GetDpi(this).PixelsPerDip);
}
