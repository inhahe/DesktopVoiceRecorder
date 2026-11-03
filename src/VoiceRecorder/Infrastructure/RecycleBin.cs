using System.IO;
using System.Runtime.InteropServices;

namespace VoiceRecorder.App.Infrastructure;

/// <summary>Deleting to the Recycle Bin, so a recording deleted by mistake can be restored.</summary>
internal static class RecycleBin
{
    private const uint FoDelete = 3;
    private const ushort FofSilent = 0x0004;
    private const ushort FofNoConfirmation = 0x0010;
    private const ushort FofAllowUndo = 0x0040;
    private const ushort FofNoErrorUi = 0x0400;
    private const ushort FofWantNukeWarning = 0x4000;

    /// <summary>
    /// Moves <paramref name="path"/> to the Recycle Bin. Throws <see cref="IOException"/> when Windows
    /// refuses, or when the user declines.
    /// </summary>
    /// <param name="owner">The window that owns Windows' question, if it asks one.</param>
    /// <remarks>
    /// The app has already asked "Move … to the Recycle Bin?", so Windows' own confirmation is turned
    /// off, but not its warning for a file that can't be recycled (one on a network share or a drive
    /// with no Recycle Bin, or larger than the bin holds): without FOF_WANTNUKEWARNING, suppressing
    /// confirmation makes Windows delete such a file permanently without a word.
    /// </remarks>
    public static void Send(string path, IntPtr owner)
    {
        var op = new ShFileOpStruct
        {
            Hwnd = owner,
            Func = FoDelete,
            From = path + "\0\0",
            Flags = FofAllowUndo | FofNoConfirmation | FofWantNukeWarning | FofSilent | FofNoErrorUi,
        };
        var result = SHFileOperation(ref op);
        if (op.AnyOperationsAborted) throw new IOException($"{Path.GetFileName(path)} was kept: it couldn't go to the Recycle Bin.");
        if (result != 0) throw new IOException($"Windows couldn't move {Path.GetFileName(path)} to the Recycle Bin (error 0x{result:X}).");
        if (File.Exists(path)) throw new IOException($"{Path.GetFileName(path)} is still there; it may be in use.");
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ShFileOpStruct
    {
        public IntPtr Hwnd;
        public uint Func;
        [MarshalAs(UnmanagedType.LPWStr)] public string From;
        [MarshalAs(UnmanagedType.LPWStr)] public string? To;
        public ushort Flags;
        [MarshalAs(UnmanagedType.Bool)] public bool AnyOperationsAborted;
        public IntPtr NameMappings;
        [MarshalAs(UnmanagedType.LPWStr)] public string? ProgressTitle;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, EntryPoint = "SHFileOperationW")]
    private static extern int SHFileOperation(ref ShFileOpStruct op);
}
