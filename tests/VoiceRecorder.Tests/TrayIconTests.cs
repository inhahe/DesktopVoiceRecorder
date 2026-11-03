using VoiceRecorder.App.Infrastructure;
using VoiceRecorder.App.ViewModels;
using VoiceRecorder.App.Views;

namespace VoiceRecorder.Tests;

/// <summary>The notification-area icon's pixels: what Windows is handed to draw.</summary>
public class TrayIconTests
{
    [Fact]
    public void Soft_edges_are_handed_over_with_straight_alpha()
    {
        // White at half opacity, as WPF renders it (premultiplied), and two pixels that need nothing.
        byte[] pixels = [128, 128, 128, 128, 10, 20, 30, 255, 0, 0, 0, 0];
        TrayIcon.Unpremultiply(pixels);
        Assert.Equal([255, 255, 255, 128, 10, 20, 30, 255, 0, 0, 0, 0], pixels);

        // A dim red at a quarter opacity keeps its hue.
        byte[] red = [0, 0, 50, 64];
        TrayIcon.Unpremultiply(red);
        Assert.Equal([0, 0, 199, 64], red);
    }

    [Fact]
    public void The_icon_carries_the_recording_badge_in_its_corner()
    {
        const int size = 32;
        byte[]? idle = null, recording = null, paused = null;
        RunSta(() =>
        {
            idle = TrayIcon.Render(MainWindow.TrayImage(TaskbarState.Idle), size);
            recording = TrayIcon.Render(MainWindow.TrayImage(TaskbarState.Recording), size);
            paused = TrayIcon.Render(MainWindow.TrayImage(TaskbarState.Paused), size);
        });

        // The app's icon: transparent outside its rounded corner, opaque in the middle.
        Assert.Equal(0, Pixel(idle!, size, 0, 0).A);
        Assert.Equal(255, Pixel(idle!, size, size / 2, size / 2).A);

        // The badge sits in the bottom-right corner: red when recording, and nothing there when idle.
        var badge = Pixel(recording!, size, 22, 22);
        Assert.Equal(255, badge.A);
        Assert.True(badge.R > 150 && badge.R > 2 * badge.G && badge.R > 2 * badge.B, $"badge colour {badge}");
        var plain = Pixel(idle!, size, 22, 22);
        Assert.False(plain.R > 150 && plain.R > 2 * plain.G && plain.R > 2 * plain.B, $"idle corner {plain}");
        Assert.NotEqual(Pixel(recording!, size, 22, 22), Pixel(paused!, size, 22, 22));

        // The rest of the icon is untouched by the badge.
        Assert.Equal(Pixel(idle!, size, 8, 8), Pixel(recording!, size, 8, 8));
    }

    private static (byte B, byte G, byte R, byte A) Pixel(byte[] bgra, int size, int x, int y)
    {
        var i = (y * size + x) * 4;
        return (bgra[i], bgra[i + 1], bgra[i + 2], bgra[i + 3]);
    }

    private static void RunSta(Action action)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try { action(); }
            catch (Exception e) { failure = e; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure is not null) throw new Xunit.Sdk.XunitException($"On the STA thread: {failure}");
    }
}
