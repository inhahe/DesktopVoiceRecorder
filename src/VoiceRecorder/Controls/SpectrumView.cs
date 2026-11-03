using System.Windows;
using System.Windows.Media;
using VoiceRecorder.Audio;

namespace VoiceRecorder.App.Controls;

/// <summary>
/// The live frequency spectrum, drawn as bars. While <see cref="MeterView.IsActive"/> it reads the
/// recorder's bands every frame, raising the drawn bars to them at once and easing them down, so the
/// display falls smoothly between the analyzer's updates; when inactive the bars settle to nothing
/// and drawing stops.
/// </summary>
/// <remarks>
/// The labels and the border pen are cached (see <see cref="MeterView"/>); the bars' gradient is
/// rebuilt when the plot moves or either of its colours changes.
/// </remarks>
public sealed class SpectrumView : MeterView
{
    private const float Ease = 0.35f;
    private const double Pad = 8, AxisHeight = 16;
    private static readonly (double Hz, string Label)[] AxisMarks = [(100, "100"), (1000, "1k"), (10000, "10k")];

    public static readonly DependencyProperty SampleRateProperty = DependencyProperty.Register(
        nameof(SampleRate), typeof(int), typeof(SpectrumView),
        new FrameworkPropertyMetadata(48000, FrameworkPropertyMetadataOptions.AffectsRender, (d, _) => ((SpectrumView)d)._axis = null));

    public static readonly DependencyProperty IdleTextProperty = DependencyProperty.Register(
        nameof(IdleText), typeof(string), typeof(SpectrumView),
        new FrameworkPropertyMetadata("", FrameworkPropertyMetadataOptions.AffectsRender, (d, _) => ((SpectrumView)d)._idle = null));

    private static readonly DependencyProperty BackgroundBrushProperty = ThemeBrush(typeof(SpectrumView), "BackgroundBrush", Brushes.WhiteSmoke);
    private static readonly DependencyProperty StrokeBrushProperty = ThemeBrush(typeof(SpectrumView), "StrokeBrush", Brushes.LightGray);
    private static readonly DependencyProperty TextBrushProperty = ThemeBrush(typeof(SpectrumView), "TextBrush", Brushes.Gray);
    private static readonly DependencyProperty AccentBrushProperty = ThemeBrush(typeof(SpectrumView), "AccentBrush", new SolidColorBrush(Color.FromRgb(0x3F, 0x51, 0xB5)));
    private static readonly DependencyProperty HotBrushProperty = ThemeBrush(typeof(SpectrumView), "HotBrush", Brushes.Red);

    private float[] _display = [];
    private Pen? _stroke;
    private Brush? _gradient;
    private (double Top, double Bottom, Color Accent, Color Hot) _gradientFor;
    private (int Band, FormattedText Text)[]? _axis;
    private FormattedText? _idle;

    public SpectrumView()
    {
        SetResourceReference(BackgroundBrushProperty, "ControlFillColorSecondaryBrush");
        SetResourceReference(StrokeBrushProperty, "CardStrokeColorDefaultBrush");
        SetResourceReference(TextBrushProperty, "TextFillColorTertiaryBrush");
        SetResourceReference(AccentBrushProperty, "AccentFillColorDefaultBrush");
        SetResourceReference(HotBrushProperty, "SystemFillColorCriticalBrush");
    }

    /// <summary>The rate of the audio being analysed, for the frequency axis.</summary>
    public int SampleRate
    {
        get => (int)GetValue(SampleRateProperty);
        set => SetValue(SampleRateProperty, value);
    }

    /// <summary>Shown in place of the bars while there is nothing to show.</summary>
    public string IdleText
    {
        get => (string)GetValue(IdleTextProperty);
        set => SetValue(IdleTextProperty, value);
    }

    protected override void ClearCache()
    {
        _stroke = null;
        _gradient = null;
        _axis = null;
        _idle = null;
    }

    protected override void Clear() => Array.Clear(_display);

    protected override bool OnFrame(double seconds)
    {
        var targets = IsActive && Source is { } s ? s.TakeSpectrumBands() : [];
        var n = Source?.SpectrumBandCount ?? targets.Length;
        if (_display.Length != n) _display = new float[n];
        // Falling, Ease covers that fraction of the way in a 60th of a second, whatever the frame
        // rate. Rising, a bar goes up at once, as meters do: eased, a short sound would be drawn at
        // a fraction of the height the analyzer gave it.
        var ease = (float)(1 - Math.Pow(1 - Ease, seconds * 60));
        var moving = false;
        for (var i = 0; i < n; i++)
        {
            var t = i < targets.Length ? targets[i] : 0f;
            var next = t > _display[i] ? t : _display[i] + (t - _display[i]) * ease;
            _display[i] = Math.Abs(t - next) < 0.002f ? t : next;
            if (_display[i] != t || t > 0) moving = true;
        }
        return moving;
    }

    protected override void OnRender(DrawingContext dc)
    {
        var w = ActualWidth;
        var h = ActualHeight;
        if (w <= 0 || h <= 0) return;

        _stroke ??= Frozen(new Pen(Theme(StrokeBrushProperty), 1));
        dc.DrawRoundedRectangle(Theme(BackgroundBrushProperty), _stroke, new Rect(0.5, 0.5, w - 1, h - 1), 6, 6);

        var plot = new Rect(Pad, Pad, Math.Max(0, w - 2 * Pad), Math.Max(0, h - 2 * Pad - AxisHeight));
        var n = _display.Length;
        var anything = _display.Any(v => v > 0.001f);

        // Idle and settled: no bars at all, just the hint, rather than a row of empty stubs.
        if (n > 0 && plot.Width > 0 && plot.Height > 0 && (anything || IsActive))
        {
            var slot = plot.Width / n;
            var bar = slot * 0.72;
            var radius = Math.Min(3, bar * 0.4);
            const double minBar = 1.5;
            var gradient = Gradient(plot);
            for (var i = 0; i < n; i++)
            {
                var barH = minBar + _display[i] * (plot.Height - minBar);
                var x = plot.Left + i * slot + (slot - bar) / 2;
                dc.DrawRoundedRectangle(gradient, null, new Rect(x, plot.Bottom - barH, bar, barH), radius, radius);
            }
            foreach (var (band, text) in Axis())
            {
                var x = plot.Left + (band + 0.5) * slot - text.Width / 2;
                dc.DrawText(text, new Point(Math.Clamp(x, plot.Left, Math.Max(plot.Left, plot.Right - text.Width)), plot.Bottom + 2));
            }
        }

        if (!anything && !IsActive && !string.IsNullOrEmpty(IdleText))
        {
            _idle ??= Text(IdleText, 12, Theme(TextBrushProperty));
            dc.DrawText(_idle, new Point((w - _idle.Width) / 2, (plot.Top + plot.Bottom - _idle.Height) / 2));
        }
    }

    /// <summary>
    /// Accent at the bottom of the plot, the critical colour at the top. It copies the two colours,
    /// so it is checked against them every frame: a theme brush can change its colour in place,
    /// which no property change reports.
    /// </summary>
    private Brush Gradient(Rect plot)
    {
        var accent = (Theme(AccentBrushProperty) as SolidColorBrush)?.Color ?? Color.FromRgb(0x3F, 0x51, 0xB5);
        var hot = (Theme(HotBrushProperty) as SolidColorBrush)?.Color ?? Colors.Red;
        var key = (plot.Top, plot.Bottom, accent, hot);
        if (_gradient is not null && _gradientFor == key) return _gradient;
        var gradient = new LinearGradientBrush(accent, hot, new Point(0, plot.Bottom), new Point(0, plot.Top))
        {
            MappingMode = BrushMappingMode.Absolute,
        };
        gradient.Freeze();
        (_gradient, _gradientFor) = (gradient, key);
        return gradient;
    }

    /// <summary>The 100 Hz, 1 kHz and 10 kHz labels and the band each falls in, for the current rate.</summary>
    private (int Band, FormattedText Text)[] Axis()
    {
        if (_axis is not null) return _axis;
        if (Source is not { } source || SampleRate < SpectrumAnalyzer.UpdatesPerSecond) return [];
        var edges = SpectrumAnalyzer.BandEdgesHz(SampleRate, source.SpectrumBandCount);
        var marks = new List<(int, FormattedText)>();
        foreach (var (hz, label) in AxisMarks)
        {
            if (hz > SampleRate / 2.0) continue;
            for (var b = 0; b < edges.Length - 1; b++)
                if (edges[b] <= hz && hz < edges[b + 1])
                {
                    marks.Add((b, Text(label, 10, Theme(TextBrushProperty))));
                    break;
                }
        }
        return _axis = marks.ToArray();
    }
}
