using System.Resources;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace VoiceRecorder.App.Infrastructure;

/// <summary>
/// An icon in the notification area (the system tray), through Shell_NotifyIcon. Create and use on
/// the UI thread; its events are raised there.
/// </summary>
/// <remarks>
/// Its messages arrive at a hidden top-level window of its own: hidden, so it never shows; top
/// level, because when Explorer restarts it broadcasts "TaskbarCreated" to top-level windows only,
/// and the icon has to be added again then or it is gone for good.
/// </remarks>
public sealed partial class TrayIcon : IDisposable
{
    private const int WmApp = 0x8000;
    private const int CallbackMessage = WmApp + 1;
    private const int NimAdd = 0, NimModify = 1, NimDelete = 2, NimSetVersion = 4;
    private const int NifMessage = 0x1, NifIcon = 0x2, NifTip = 0x4, NifInfo = 0x10, NifShowTip = 0x80;
    private const int NiifInfo = 0x1, NiifWarning = 0x2;
    private const int NotifyIconVersion4 = 4;
    private const int WmContextMenu = 0x007B, NinSelect = 0x0400, NinKeySelect = 0x0401, NinBalloonUserClick = 0x0405;

    private static readonly int TaskbarCreated = RegisterWindowMessage("TaskbarCreated");

    private readonly HwndSource _window;
    private IntPtr _icon;
    private string _tip = "";
    private bool _added;

    public TrayIcon()
    {
        _window = new HwndSource(new HwndSourceParameters("VoiceRecorderTray") { WindowStyle = 0, Width = 0, Height = 0 });
        _window.AddHook(OnMessage);
    }

    /// <summary>The icon was clicked (or chosen with the keyboard).</summary>
    public event Action? Activated;

    /// <summary>The icon was right-clicked: show its menu at this point, in screen pixels.</summary>
    public event Action<Point>? MenuRequested;

    /// <summary>A notification the icon showed was clicked.</summary>
    public event Action? NotificationClicked;

    /// <summary>The window that receives the icon's messages, for a menu that must take the foreground.</summary>
    public IntPtr Handle => _window.Handle;

    /// <summary>
    /// Whether the notification area has the icon: it refuses it before the taskbar exists (an app
    /// started with Windows) or while Explorer restarts, and the icon is added once the taskbar appears.
    /// </summary>
    public bool IsShown => _added;

    /// <summary>Shows the icon, or changes it, with <paramref name="tip"/> as its tooltip.</summary>
    /// <param name="image">Drawn at the notification area's icon size.</param>
    public void Update(ImageSource image, string tip)
    {
        var old = _icon;
        _icon = CreateIcon(image, IconSize());
        _tip = tip.Length > 127 ? tip[..127] : tip;
        if (!_added)
        {
            Add();
        }
        else
        {
            var data = Data(NifMessage | NifIcon | NifTip | NifShowTip);
            Shell_NotifyIcon(NimModify, ref data);
        }
        if (old != IntPtr.Zero) DestroyIcon(old);
    }

    /// <summary>Gives the notification area the icon, asking for version 4 behaviour.</summary>
    private void Add()
    {
        var data = Data(NifMessage | NifIcon | NifTip | NifShowTip);
        _added = Shell_NotifyIcon(NimAdd, ref data);
        if (!_added)
        {
            // Already there (added again on a TaskbarCreated queued behind the add that worked)?
            // Then modifying it succeeds.
            _added = Shell_NotifyIcon(NimModify, ref data);
            if (!_added) AppLog.Error("The notification area refused the icon");
            return;
        }
        data.uVersion = NotifyIconVersion4;
        Shell_NotifyIcon(NimSetVersion, ref data);
    }

    /// <summary>Changes only the tooltip.</summary>
    public void SetTip(string tip)
    {
        if (!_added || tip == _tip) return;
        _tip = tip.Length > 127 ? tip[..127] : tip;
        var data = Data(NifTip | NifShowTip);
        Shell_NotifyIcon(NimModify, ref data);
    }

    /// <summary>Shows a notification from the icon: Windows' own, with the app's name and icon.</summary>
    /// <param name="warning">Shown as a warning rather than for information.</param>
    public void Notify(string title, string text, bool warning = false)
    {
        if (!_added) return;
        var data = Data(NifInfo);
        data.szInfoTitle = title.Length > 63 ? title[..63] : title;
        data.szInfo = text.Length > 255 ? text[..255] : text;
        data.dwInfoFlags = warning ? NiifWarning : NiifInfo;
        Shell_NotifyIcon(NimModify, ref data);
    }

    private NotifyIconData Data(int flags) => new()
    {
        cbSize = Marshal.SizeOf<NotifyIconData>(),
        hWnd = _window.Handle,
        uID = 1,
        uFlags = flags,
        uCallbackMessage = CallbackMessage,
        hIcon = _icon,
        szTip = _tip,
        szInfo = "",
        szInfoTitle = "",
    };

    private IntPtr OnMessage(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == TaskbarCreated && _icon != IntPtr.Zero)
        {
            // A taskbar has appeared (Explorer started or restarted): its notification area starts
            // empty, whether or not an earlier one had the icon.
            Add();
        }
        else if (msg == CallbackMessage)
        {
            // Version 4: the event in lParam's low word, the anchor point in wParam.
            switch (lParam.ToInt32() & 0xFFFF)
            {
                case NinSelect or NinKeySelect:
                    Activated?.Invoke();
                    break;
                case WmContextMenu:
                    var x = (short)(wParam.ToInt64() & 0xFFFF);
                    var y = (short)((wParam.ToInt64() >> 16) & 0xFFFF);
                    MenuRequested?.Invoke(new Point(x, y));
                    break;
                case NinBalloonUserClick:
                    NotificationClicked?.Invoke();
                    break;
            }
            handled = true;
        }
        return IntPtr.Zero;
    }

    /// <summary>The notification area's icon size, in pixels, at the primary screen's DPI.</summary>
    internal static int IconSize()
    {
        var dpi = GetDpiForSystem();
        return GetSystemMetricsForDpi(SmCxSmIcon, dpi);
    }

    /// <summary>Renders <paramref name="image"/> into a new HICON, which the caller destroys.</summary>
    private static IntPtr CreateIcon(ImageSource image, int size)
    {
        var pixels = Render(image, size);
        var header = new BitmapInfoHeader
        {
            biSize = Marshal.SizeOf<BitmapInfoHeader>(),
            biWidth = size,
            biHeight = -size, // top-down, as rendered
            biPlanes = 1,
            biBitCount = 32,
        };
        var color = CreateDIBSection(IntPtr.Zero, ref header, 0, out var bits, IntPtr.Zero, 0);
        Marshal.Copy(pixels, 0, bits, pixels.Length);
        var mask = CreateBitmap(size, size, 1, 1, IntPtr.Zero); // all opaque: the alpha decides
        var info = new IconInfo { fIcon = true, hbmMask = mask, hbmColor = color };
        var icon = CreateIconIndirect(ref info);
        DeleteObject(color);
        DeleteObject(mask);
        return icon;
    }

    /// <summary>
    /// Draws <paramref name="image"/> into a square of <paramref name="size"/> pixels, as an icon's
    /// colour bitmap holds it: 32-bit BGRA rows, top row first, alpha straight.
    /// </summary>
    internal static byte[] Render(ImageSource image, int size)
    {
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen()) dc.DrawImage(image, new Rect(0, 0, size, size));
        var bitmap = new RenderTargetBitmap(size, size, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        var pixels = new byte[size * size * 4];
        bitmap.CopyPixels(pixels, size * 4, 0);
        Unpremultiply(pixels);
        return pixels;
    }

    /// <summary>
    /// Turns BGRA pixels whose colour is premultiplied by their alpha (as WPF renders) into straight
    /// alpha (as Windows reads an icon), in place. Without it every soft edge draws dark.
    /// </summary>
    internal static void Unpremultiply(Span<byte> bgra)
    {
        for (var i = 0; i + 3 < bgra.Length; i += 4)
        {
            int a = bgra[i + 3];
            if (a is 0 or 255) continue;
            for (var c = 0; c < 3; c++) bgra[i + c] = (byte)Math.Min(255, (bgra[i + c] * 255 + a / 2) / a);
        }
    }

    private static IReadOnlyList<BitmapFrame>? s_appIconFrames;

    /// <summary>
    /// The app's own icon, at its sharpest for <paramref name="pixels"/> pixels: the smallest of its
    /// sizes that is at least that big, so it is only ever scaled down.
    /// </summary>
    public static ImageSource AppIcon(int pixels)
    {
        var frames = s_appIconFrames ??= LoadAppIcon();
        return frames.OrderBy(f => f.PixelWidth < pixels ? int.MaxValue - f.PixelWidth : f.PixelWidth).First();
    }

    /// <summary>The sizes in the app's icon, read from the assembly's own resources (so no Application is needed).</summary>
    private static IReadOnlyList<BitmapFrame> LoadAppIcon()
    {
        var assembly = typeof(TrayIcon).Assembly;
        var resources = new ResourceManager(assembly.GetName().Name + ".g", assembly);
        using var stream = resources.GetStream("assets/voicerecorder.ico")
            ?? throw new InvalidOperationException("The app's icon is missing from its resources");
        var decoder = new IconBitmapDecoder(stream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
        foreach (var frame in decoder.Frames) frame.Freeze();
        return decoder.Frames;
    }

    public void Dispose()
    {
        if (_added)
        {
            var data = Data(0);
            Shell_NotifyIcon(NimDelete, ref data);
            _added = false;
        }
        if (_icon != IntPtr.Zero) DestroyIcon(_icon);
        _icon = IntPtr.Zero;
        _window.Dispose();
    }

    private const int SmCxSmIcon = 49;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NotifyIconData
    {
        public int cbSize;
        public IntPtr hWnd;
        public int uID;
        public int uFlags;
        public int uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string szTip;
        public int dwState;
        public int dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string szInfo;
        public int uVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string szInfoTitle;
        public int dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfoHeader
    {
        public int biSize;
        public int biWidth;
        public int biHeight;
        public short biPlanes;
        public short biBitCount;
        public int biCompression;
        public int biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public int biClrUsed;
        public int biClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IconInfo
    {
        [MarshalAs(UnmanagedType.Bool)] public bool fIcon;
        public int xHotspot;
        public int yHotspot;
        public IntPtr hbmMask;
        public IntPtr hbmColor;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, EntryPoint = "Shell_NotifyIconW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Shell_NotifyIcon(int message, ref NotifyIconData data);

    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16, EntryPoint = "RegisterWindowMessageW")]
    private static partial int RegisterWindowMessage(string name);

    [LibraryImport("user32.dll")]
    private static partial uint GetDpiForSystem();

    [LibraryImport("user32.dll")]
    private static partial int GetSystemMetricsForDpi(int index, uint dpi);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateDIBSection(IntPtr hdc, ref BitmapInfoHeader header, uint usage, out IntPtr bits, IntPtr section, uint offset);

    [LibraryImport("gdi32.dll")]
    private static partial IntPtr CreateBitmap(int width, int height, uint planes, uint bitCount, IntPtr bits);

    [DllImport("user32.dll")]
    private static extern IntPtr CreateIconIndirect(ref IconInfo info);

    [LibraryImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DeleteObject(IntPtr handle);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DestroyIcon(IntPtr icon);
}
