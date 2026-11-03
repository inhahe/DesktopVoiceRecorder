using System.Globalization;
using System.Windows;
using System.Windows.Media;
using VoiceRecorder.Audio;
using VoiceRecorder.Recording;

namespace VoiceRecorder.App.Controls;

/// <summary>
/// The live frequency spectrum, drawn as bars. While <see cref="IsActive"/> it reads the
/// recorder's bands every frame and eases the drawn bars towards them, so the display stays smooth
/// between the analyzer's (coarser) updates; when inactive the bars settle to nothing and drawing stops.
/// </summary>
/// <remarks>
/// Drawn every frame while active, so nothing that doesn't change is rebuilt per frame: the theme
/// brushes are resource references (WPF updates them when the theme changes), and the labels, the
/// border pen and the bars' gradient are cached until a brush, the DPI, the size or the rate changes.
/// </remarks>
public sealed class SpectrumView : FrameworkElement
{
    private const float Ease = 0.35f;
    private const double Pad = 8, AxisHeight = 16;
    private static readonly (double Hz, string Label)[] AxisMarks = [(100, "100"), (1000, "1k"), (10000, "10k")];

    public static readonly DependencyProperty SourceProperty = DependencyProperty.Register(
        nameof(Source), typeof(Recorder), typeof(SpectrumView), new PropertyMetadata(null));

    public static readonly DependencyProperty IsActiveProperty = DependencyProperty.Register(
        nameof(IsActive), typeof(bool), typeof(SpectrumView), new PropertyMetadata(false, (d, _) => ((SpectrumView)d).Wake()));

    public static readonly DependencyProperty SampleRateProperty = DependencyProperty.Register(
        nameof(SampleRate), typeof(int), typeof(SpectrumView),
        new FrameworkPropertyMetadata(48000, FrameworkPropertyMetadataOptions.AffectsRender, (d, _) => ((SpectrumView)d)._axis = null));

    public static readonly DependencyProperty IdleTextProperty = DependencyProperty.Register(
        nameof(IdleText), typeof(string), typeof(SpectrumView),
        new FrameworkPropertyMetadata("", FrameworkPropertyMetadataOptions.AffectsRender, (d, _) => ((SpectrumView)d)._idle = null));

    private static readonly DependencyProperty BackgroundBrushProperty = ThemeBrush("BackgroundBrush", Brushes.WhiteSmoke);
    private static readonly DependencyProperty StrokeBrushProperty = ThemeBrush("StrokeBrush", Brushes.LightGray);
    private static readonly DependencyProperty TextBrushProperty = ThemeBrush("TextBrush", Brushes.Gray);
    private static readonly DependencyProperty AccentBrushProperty = ThemeBrush("AccentBrush", new SolidColorBrush(Color.FromRgb(0x3F, 0x51, 0xB5)));
    private static readonly DependencyProperty HotBrushProperty = ThemeBrush("HotBrush", Brushes.Red);

    private static DependencyProperty ThemeBrush(string name, Brush fallback) => DependencyProperty.Register(
        name, typeof(Brush), typeof(SpectrumView),
        new FrameworkPropertyMetadata(fallback, FrameworkPropertyMetadataOptions.AffectsRender, (d, _) => ((SpectrumView)d).ClearCache()));

    private float[] _display = [];
    private bool _rendering;
    private Pen? _stroke;
    private Brush? _gradient;
    private double _gradientTop, _gradientBottom;
    private (int Band, FormattedText Text)[]? _axis;
    private FormattedText? _idle;

    public SpectrumView()
    {
        SetResourceReference(BackgroundBrushProperty, "ControlFillColorSecondaryBrush");
        SetResourceReference(StrokeBrushProperty, "CardStrokeColorDefaultBrush");
        SetResourceReference(TextBrushProperty, "TextFillColorTertiaryBrush");
        SetResourceReference(AccentBrushProperty, "AccentFillColorDefaultBrush");
        SetResourceReference(HotBrushProperty, "SystemFillColorCriticalBrush");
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

    private Brush Theme(DependencyProperty p) => (Brush)GetValue(p);

    private void ClearCache()
    {
        _stroke = null;
        _gradient = null;
        _axis = null;
        _idle = null;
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
        var targets = IsActive && Source is { } s ? s.SpectrumBands : [];
        var n = Source?.Analyzer.BandCount ?? targets.Length;
        if (_display.Length != n) _display = new float[n];
        var moving = false;
        for (var i = 0; i < n; i++)
        {
            var t = i < targets.Length ? targets[i] : 0f;
            var next = _display[i] + (t - _display[i]) * Ease;
            _display[i] = Math.Abs(t - next) < 0.002f ? t : next;
            if (_display[i] != t || t > 0) moving = true;
        }
        InvalidateVisual();
        if (!IsActive && !moving) Sleep();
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
            _idle ??= Text(IdleText, 12);
            dc.DrawText(_idle, new Point((w - _idle.Width) / 2, (plot.Top + plot.Bottom - _idle.Height) / 2));
        }
    }

    /// <summary>Accent at the bottom of the plot, the critical colour at the top; rebuilt when the plot moves.</summary>
    private Brush Gradient(Rect plot)
    {
        if (_gradient is not null && _gradientTop == plot.Top && _gradientBottom == plot.Bottom) return _gradient;
        var accent = (Theme(AccentBrushProperty) as SolidColorBrush)?.Color ?? Color.FromRgb(0x3F, 0x51, 0xB5);
        var hot = (Theme(HotBrushProperty) as SolidColorBrush)?.Color ?? Colors.Red;
        var gradient = new LinearGradientBrush(accent, hot, new Point(0, plot.Bottom), new Point(0, plot.Top))
        {
            MappingMode = BrushMappingMode.Absolute,
        };
        gradient.Freeze();
        (_gradient, _gradientTop, _gradientBottom) = (gradient, plot.Top, plot.Bottom);
        return gradient;
    }

    /// <summary>The 100 Hz, 1 kHz and 10 kHz labels and the band each falls in, for the current rate.</summary>
    private (int Band, FormattedText Text)[] Axis()
    {
        if (_axis is not null) return _axis;
        if (Source is not { } source) return [];
        var edges = source.Analyzer.BandEdgeBins;
        var binHz = (double)SampleRate / SpectrumAnalyzer.FftSize;
        var marks = new List<(int, FormattedText)>();
        foreach (var (hz, label) in AxisMarks)
        {
            if (hz > SampleRate / 2.0) continue;
            for (var b = 0; b < edges.Count - 1; b++)
                if (edges[b] * binHz <= hz && hz < edges[b + 1] * binHz)
                {
                    marks.Add((b, Text(label, 10)));
                    break;
                }
        }
        return _axis = marks.ToArray();
    }

    private static Pen Frozen(Pen pen)
    {
        if (pen.CanFreeze) pen.Freeze();
        return pen;
    }

    private FormattedText Text(string s, double size) => new(s, CultureInfo.CurrentUICulture,
        FlowDirection.LeftToRight, new Typeface("Segoe UI"), size, Theme(TextBrushProperty), VisualTreeHelper.GetDpi(this).PixelsPerDip);
}
