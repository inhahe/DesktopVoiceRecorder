using System.Windows;
using System.Windows.Media;

namespace VoiceRecorder.App.Infrastructure;

/// <summary>
/// Small vector images for places that need an ImageSource rather than a font glyph: the taskbar
/// overlay badge and the taskbar thumbnail buttons.
/// </summary>
internal static class Glyphs
{
    private static readonly Brush Red = Frozen(new SolidColorBrush(Color.FromRgb(0xE5, 0x39, 0x35)));
    private static readonly Brush Amber = Frozen(new SolidColorBrush(Color.FromRgb(0xF9, 0xA8, 0x25)));
    private static readonly Brush Ink = Frozen(new SolidColorBrush(Color.FromRgb(0x30, 0x30, 0x30)));
    private static readonly Brush White = Brushes.White;

    public static ImageSource RecordingBadge { get; } = Image(
        new GeometryDrawing(White, null, new EllipseGeometry(new Point(8, 8), 8, 8)),
        new GeometryDrawing(Red, null, new EllipseGeometry(new Point(8, 8), 6.5, 6.5)));

    public static ImageSource PausedBadge { get; } = Image(
        new GeometryDrawing(White, null, new EllipseGeometry(new Point(8, 8), 8, 8)),
        new GeometryDrawing(Ink, null, Geometry.Parse("M5,4 h2.2 v8 h-2.2 z M8.8,4 h2.2 v8 h-2.2 z")));

    public static ImageSource WarningBadge { get; } = Image(
        new GeometryDrawing(Amber, new Pen(White, 1), Geometry.Parse("M8,0.8 L15.4,14.6 H0.6 Z")),
        new GeometryDrawing(Ink, null, Geometry.Parse("M7.2,5 h1.6 v5 h-1.6 z M7.2,11.2 h1.6 v1.6 h-1.6 z")));

    public static ImageSource RecordButton { get; } = Image(
        new GeometryDrawing(Red, null, new EllipseGeometry(new Point(8, 8), 6, 6)));

    public static ImageSource PauseButton { get; } = Image(
        new GeometryDrawing(Brushes.Transparent, null, new RectangleGeometry(new Rect(0, 0, 16, 16))),
        new GeometryDrawing(White, null, Geometry.Parse("M4,3 h3 v10 h-3 z M9,3 h3 v10 h-3 z")));

    public static ImageSource ResumeButton { get; } = Image(
        new GeometryDrawing(Brushes.Transparent, null, new RectangleGeometry(new Rect(0, 0, 16, 16))),
        new GeometryDrawing(White, null, Geometry.Parse("M4,2.5 L13.5,8 L4,13.5 Z")));

    public static ImageSource StopButton { get; } = Image(
        new GeometryDrawing(Brushes.Transparent, null, new RectangleGeometry(new Rect(0, 0, 16, 16))),
        new GeometryDrawing(White, null, new RectangleGeometry(new Rect(3, 3, 10, 10), 1, 1)));

    private static ImageSource Image(params Drawing[] drawings)
    {
        var group = new DrawingGroup();
        foreach (var d in drawings) group.Children.Add(d);
        var image = new DrawingImage(group);
        image.Freeze();
        return image;
    }

    private static Brush Frozen(SolidColorBrush b)
    {
        b.Freeze();
        return b;
    }
}
