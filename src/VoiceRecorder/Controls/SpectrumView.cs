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
public sealed class SpectrumView : FrameworkElement
{
    private const float Ease = 0.35f;

    public static readonly DependencyProperty SourceProperty = DependencyProperty.Register(
        nameof(Source), typeof(Recorder), typeof(SpectrumView), new PropertyMetadata(null));

    public static readonly DependencyProperty IsActiveProperty = DependencyProperty.Register(
        nameof(IsActive), typeof(bool), typeof(SpectrumView), new PropertyMetadata(false, (d, _) => ((SpectrumView)d).Wake()));

    public static readonly DependencyProperty SampleRateProperty = DependencyProperty.Register(
        nameof(SampleRate), typeof(int), typeof(SpectrumView), new FrameworkPropertyMetadata(48000, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty IdleTextProperty = DependencyProperty.Register(
        nameof(IdleText), typeof(string), typeof(SpectrumView), new FrameworkPropertyMetadata("", FrameworkPropertyMetadataOptions.AffectsRender));

    private float[] _display = [];
    private bool _rendering;

    public SpectrumView()
    {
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

        var background = (TryFindResource("ControlFillColorSecondaryBrush") as Brush) ?? Brushes.WhiteSmoke;
        var stroke = TryFindResource("CardStrokeColorDefaultBrush") as Brush;
        var text = (TryFindResource("TextFillColorTertiaryBrush") as Brush) ?? Brushes.Gray;
        var accent = (TryFindResource("AccentFillColorDefaultBrush") as SolidColorBrush)?.Color ?? Color.FromRgb(0x3F, 0x51, 0xB5);
        var hot = (TryFindResource("SystemFillColorCriticalBrush") as SolidColorBrush)?.Color ?? Colors.Red;
        dc.DrawRoundedRectangle(background, stroke is null ? null : new Pen(stroke, 1), new Rect(0.5, 0.5, w - 1, h - 1), 6, 6);

        const double pad = 8, axis = 16;
        var plot = new Rect(pad, pad, Math.Max(0, w - 2 * pad), Math.Max(0, h - 2 * pad - axis));
        var n = _display.Length;
        var anything = _display.Any(v => v > 0.001f);

        // Idle and settled: no bars at all, just the hint, rather than a row of empty stubs.
        if (n > 0 && plot.Width > 0 && plot.Height > 0 && (anything || IsActive))
        {
            var gradient = new LinearGradientBrush(accent, hot, new Point(0, plot.Bottom), new Point(0, plot.Top))
            {
                MappingMode = BrushMappingMode.Absolute,
            };
            gradient.Freeze();
            var slot = plot.Width / n;
            var bar = slot * 0.72;
            var radius = Math.Min(3, bar * 0.4);
            var minBar = 1.5;
            for (var i = 0; i < n; i++)
            {
                var barH = minBar + _display[i] * (plot.Height - minBar);
                var x = plot.Left + i * slot + (slot - bar) / 2;
                dc.DrawRoundedRectangle(gradient, null, new Rect(x, plot.Bottom - barH, bar, barH), radius, radius);
            }
            DrawAxis(dc, plot, text, slot);
        }

        if (!anything && !IsActive && !string.IsNullOrEmpty(IdleText))
        {
            var ft = Text(IdleText, 12, text);
            dc.DrawText(ft, new Point((w - ft.Width) / 2, (plot.Top + plot.Bottom - ft.Height) / 2));
        }
    }

    /// <summary>Labels 100 Hz, 1 kHz and 10 kHz under the bands that hold them.</summary>
    private void DrawAxis(DrawingContext dc, Rect plot, Brush text, double slot)
    {
        if (Source is not { } source) return;
        var edges = source.Analyzer.BandEdgeBins;
        var binHz = (double)SampleRate / SpectrumAnalyzer.FftSize;
        foreach (var (hz, label) in new[] { (100.0, "100"), (1000.0, "1k"), (10000.0, "10k") })
        {
            if (hz > SampleRate / 2.0) continue;
            var band = -1;
            for (var b = 0; b < edges.Count - 1; b++)
                if (edges[b] * binHz <= hz && hz < edges[b + 1] * binHz) band = b;
            if (band < 0) continue;
            var ft = Text(label, 10, text);
            var x = plot.Left + (band + 0.5) * slot - ft.Width / 2;
            dc.DrawText(ft, new Point(Math.Clamp(x, plot.Left, plot.Right - ft.Width), plot.Bottom + 2));
        }
    }

    private FormattedText Text(string s, double size, Brush brush) => new(s, CultureInfo.CurrentUICulture,
        FlowDirection.LeftToRight, new Typeface("Segoe UI"), size, brush, VisualTreeHelper.GetDpi(this).PixelsPerDip);
}
