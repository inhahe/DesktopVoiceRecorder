using System.Globalization;
using System.Windows;
using System.Windows.Media;
using VoiceRecorder.Recording;

namespace VoiceRecorder.App.Controls;

/// <summary>
/// What the live meters share: a <see cref="Source"/> to read from, a per-frame hook that runs only
/// while there is something to draw, and theme brushes they can draw with every frame.
/// </summary>
/// <remarks>
/// Drawn every frame while active, so nothing that doesn't change is rebuilt per frame. The theme
/// brushes are resource references on private dependency properties (<see cref="ThemeBrush"/>), so
/// a theme change reaches them without a lookup per frame, and a subclass caches what it builds
/// from them (labels, pens) until <see cref="ClearCache"/>, which runs when a brush or the DPI
/// changes. Anything that copies a brush's colour must also check it, since a theme brush can
/// change its colour in place.
/// </remarks>
public abstract class MeterView : FrameworkElement
{
    public static readonly DependencyProperty SourceProperty = DependencyProperty.Register(
        nameof(Source), typeof(Recorder), typeof(MeterView), new PropertyMetadata(null));

    public static readonly DependencyProperty IsActiveProperty = DependencyProperty.Register(
        nameof(IsActive), typeof(bool), typeof(MeterView), new PropertyMetadata(false, (d, _) => ((MeterView)d).Wake()));

    private bool _rendering;

    protected MeterView()
    {
        Loaded += (_, _) => Wake();
        Unloaded += (_, _) => Sleep();
    }

    public Recorder? Source
    {
        get => (Recorder?)GetValue(SourceProperty);
        set => SetValue(SourceProperty, value);
    }

    /// <summary>Capture is running: read the source every frame. When it stops, the meter settles to nothing and stops drawing.</summary>
    public bool IsActive
    {
        get => (bool)GetValue(IsActiveProperty);
        set => SetValue(IsActiveProperty, value);
    }

    /// <summary>
    /// Registers a brush property for <paramref name="owner"/>, to be pointed at a theme resource
    /// with <see cref="FrameworkElement.SetResourceReference"/>; <paramref name="fallback"/> until then.
    /// </summary>
    protected static DependencyProperty ThemeBrush(Type owner, string name, Brush fallback) => DependencyProperty.Register(
        name, typeof(Brush), owner,
        new FrameworkPropertyMetadata(fallback, FrameworkPropertyMetadataOptions.AffectsRender, (d, _) => ((MeterView)d).ClearCache()));

    protected Brush Theme(DependencyProperty brush) => (Brush)GetValue(brush);

    /// <summary>Drops what was built from the brushes or for the DPI, to be rebuilt at the next render.</summary>
    protected abstract void ClearCache();

    /// <summary>
    /// Advances the meter by a frame, at <paramref name="renderingTime"/>; returns whether anything
    /// is still moving. Once the meter is inactive and nothing moves, frames stop.
    /// </summary>
    protected abstract bool OnFrame(TimeSpan renderingTime);

    /// <summary>Frames are about to start again after a pause.</summary>
    protected virtual void OnWake() { }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        ClearCache();
        base.OnDpiChanged(oldDpi, newDpi);
    }

    protected static Pen Frozen(Pen pen)
    {
        if (pen.CanFreeze) pen.Freeze();
        return pen;
    }

    protected FormattedText Text(string s, double size, Brush brush) => new(s, CultureInfo.CurrentUICulture,
        FlowDirection.LeftToRight, new Typeface("Segoe UI"), size, brush, VisualTreeHelper.GetDpi(this).PixelsPerDip);

    private void Wake()
    {
        if (_rendering || !IsLoaded) return;
        _rendering = true;
        OnWake();
        CompositionTarget.Rendering += Frame;
    }

    private void Sleep()
    {
        if (!_rendering) return;
        _rendering = false;
        CompositionTarget.Rendering -= Frame;
    }

    private void Frame(object? sender, EventArgs e)
    {
        var moving = OnFrame(((RenderingEventArgs)e).RenderingTime);
        InvalidateVisual();
        if (!IsActive && !moving) Sleep();
    }
}
