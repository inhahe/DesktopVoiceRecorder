using System.Globalization;
using System.Windows;
using System.Windows.Media;
using VoiceRecorder.Audio;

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
        nameof(Source), typeof(IMeterSource), typeof(MeterView), new PropertyMetadata(null, (d, _) => ((MeterView)d).OnSourceChanged()));

    public static readonly DependencyProperty IsActiveProperty = DependencyProperty.Register(
        nameof(IsActive), typeof(bool), typeof(MeterView), new PropertyMetadata(false, (d, _) => ((MeterView)d).Wake()));

    private bool _rendering;
    private TimeSpan _lastFrame;
    private bool _sourceChanged;

    protected MeterView()
    {
        Loaded += (_, _) => Wake();
        Unloaded += (_, _) => Sleep();
    }

    /// <summary>What the meter reads: the recorder while it captures, the player while it plays.</summary>
    public IMeterSource? Source
    {
        get => (IMeterSource?)GetValue(SourceProperty);
        set => SetValue(SourceProperty, value);
    }

    /// <summary>The source has sound coming: read it every frame. When it stops, the meter settles to nothing and stops drawing.</summary>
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
    /// Advances the meter by <paramref name="seconds"/> (since the previous frame, never 0, at most
    /// a quarter of a second); returns whether anything is still moving. Once the meter is inactive
    /// and nothing moves, frames stop. Movement must be in seconds, not frames, or the meter would
    /// run faster on a 144 Hz display than on a 60 Hz one.
    /// </summary>
    protected abstract bool OnFrame(double seconds);

    /// <summary>Drops what the meter shows, bars and peak marks, to start afresh on a new source.</summary>
    protected abstract void Clear();

    /// <summary>
    /// A new source the meter reads (the microphone opened during playback, or closed with a
    /// recording playing) starts it afresh: eased over instead, the old source's bars and peak
    /// marks would stand over the new one's, a hold mark re-taking the easing bar's level. A new
    /// source while the meter is idle (capture ended with a recording paused) lets the bars ease
    /// down. Judged at the next frame, once <see cref="IsActive"/> has caught up too: the two
    /// change together, in whatever order they are told.
    /// </summary>
    private void OnSourceChanged()
    {
        _sourceChanged = true;
        Wake();
    }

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
        _lastFrame = TimeSpan.Zero;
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
        var now = ((RenderingEventArgs)e).RenderingTime;
        var seconds = _lastFrame == TimeSpan.Zero ? 1 / 60.0 : Math.Min((now - _lastFrame).TotalSeconds, 0.25);
        if (seconds <= 0) return; // WPF can raise Rendering more than once for one frame
        _lastFrame = now;
        if (_sourceChanged)
        {
            _sourceChanged = false;
            if (IsActive) Clear();
        }
        var moving = OnFrame(seconds);
        InvalidateVisual();
        if (!IsActive && !moving) Sleep();
    }
}
