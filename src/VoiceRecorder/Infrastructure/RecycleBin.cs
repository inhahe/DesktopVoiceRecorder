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

    /// <summary>Moves <paramref name="path"/> to the Recycle Bin. Throws <see cref="IOException"/> when Windows refuses.</summary>
    public static void Send(string path)
    {
        var op = new ShFileOpStruct
        {
            Func = FoDelete,
            From = path + "\0\0",
            Flags = FofAllowUndo | FofNoConfirmation | FofSilent | FofNoErrorUi,
        };
        var result = SHFileOperation(ref op);
        if (result != 0) throw new IOException($"Windows couldn't move {Path.GetFileName(path)} to the Recycle Bin (error 0x{result:X}).");
        if (op.AnyOperationsAborted) throw new IOException($"Moving {Path.GetFileName(path)} to the Recycle Bin was cancelled.");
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
