using System.Globalization;
using System.Windows;
using System.Windows.Media;
using VoiceRecorder.Audio;

namespace VoiceRecorder.App.Controls;

/// <summary>
/// A peak level meter, one bar per channel, in dBFS from -60 to 0, with a peak-hold mark.
/// Green below -12 dB, amber to -3 dB, red above. Bars rise instantly and fall at a fixed rate, the
/// way hardware meters do, so a brief peak is visible long enough to see.
/// </summary>
/// <remarks>The scale's labels and the hold mark's pen are cached (see <see cref="MeterView"/>).</remarks>
public sealed class LevelMeterView : MeterView
{
    private const float FloorDb = -60f;
    private const float FallDbPerSecond = 26f;
    private const double HoldSeconds = 1.5;
    private static readonly float[] Ticks = [-48, -36, -24, -12, -6, -3, 0];

    public static readonly DependencyProperty ChannelsProperty = DependencyProperty.Register(
        nameof(Channels), typeof(int), typeof(LevelMeterView), new FrameworkPropertyMetadata(1, FrameworkPropertyMetadataOptions.AffectsRender));

    private static readonly DependencyProperty TrackBrushProperty = ThemeBrush(typeof(LevelMeterView), "TrackBrush", Brushes.WhiteSmoke);
    private static readonly DependencyProperty TextBrushProperty = ThemeBrush(typeof(LevelMeterView), "TextBrush", Brushes.Gray);
    private static readonly DependencyProperty GreenBrushProperty = ThemeBrush(typeof(LevelMeterView), "GreenBrush", Brushes.Green);
    private static readonly DependencyProperty AmberBrushProperty = ThemeBrush(typeof(LevelMeterView), "AmberBrush", Brushes.Orange);
    private static readonly DependencyProperty RedBrushProperty = ThemeBrush(typeof(LevelMeterView), "RedBrush", Brushes.Red);
    private static readonly DependencyProperty HoldBrushProperty = ThemeBrush(typeof(LevelMeterView), "HoldBrush", Brushes.Black);

    private float[] _level = [FloorDb];
    private float[] _hold = [FloorDb];
    private double[] _holdAge = [0];
    private TimeSpan _last;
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
    }

    /// <summary>Bars to draw while idle; while active the audio's own channel count wins.</summary>
    public int Channels
    {
        get => (int)GetValue(ChannelsProperty);
        set => SetValue(ChannelsProperty, value);
    }

    protected override void ClearCache()
    {
        _tickLabels = null;
        _channelLabels = null;
        _holdPen = null;
    }

    protected override void OnWake() => _last = TimeSpan.Zero;

    protected override bool OnFrame(TimeSpan now)
    {
        var dt = _last == TimeSpan.Zero ? 1 / 60.0 : Math.Clamp((now - _last).TotalSeconds, 0, 0.25);
        _last = now;
        if (dt == 0) return true; // the same frame reported twice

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
        return moving;
    }

    protected override void OnRender(DrawingContext dc)
    {
        var w = ActualWidth;
        var h = ActualHeight;
        if (w <= 0 || h <= 0) return;
        var text = Theme(TextBrushProperty);
        _tickLabels ??= Ticks.Select(t => Text(t == 0 ? "0" : t.ToString(CultureInfo.InvariantCulture), 9, text)).ToArray();
        _channelLabels ??= [Text("L", 10, text), Text("R", 10, text)];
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
}
