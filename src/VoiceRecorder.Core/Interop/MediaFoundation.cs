using System.Runtime.InteropServices;

namespace VoiceRecorder.Interop;

// Classic COM interop for the slice of Media Foundation the AAC and WMA encoders use: the sink
// writer, the source reader (for rewriting a fragmented .m4a as a plain one), media types, samples
// and buffers, and the encoder output-type enumeration. NAudio has these too, but keeps them
// internal.
//
// A [ComImport] interface can't inherit its base's vtable slots, so IMFMediaType and IMFSample
// repeat IMFAttributes' 30 methods first, in order. Only the order matters to COM; the names and
// the parameter types of the methods never called are placeholders.

[ComImport, Guid("2cd2d921-c447-44a7-a13c-4adabfc247e3"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IMFAttributes
{
    void GetItem([In] ref Guid key, IntPtr value);
    void GetItemType([In] ref Guid key, out int type);
    void CompareItem([In] ref Guid key, IntPtr value, [MarshalAs(UnmanagedType.Bool)] out bool result);
    void Compare(IMFAttributes theirs, int matchType, [MarshalAs(UnmanagedType.Bool)] out bool result);
    void GetUINT32([In] ref Guid key, out int value);
    void GetUINT64([In] ref Guid key, out long value);
    void GetDouble([In] ref Guid key, out double value);
    void GetGUID([In] ref Guid key, out Guid value);
    void GetStringLength([In] ref Guid key, out int length);
    void GetString([In] ref Guid key, IntPtr value, int size, out int length);
    void GetAllocatedString([In] ref Guid key, out IntPtr value, out int length);
    void GetBlobSize([In] ref Guid key, out int size);
    void GetBlob([In] ref Guid key, IntPtr buffer, int size, out int blobSize);
    void GetAllocatedBlob([In] ref Guid key, out IntPtr buffer, out int size);
    void GetUnknown([In] ref Guid key, [In] ref Guid iid, out IntPtr unknown);
    void SetItem([In] ref Guid key, IntPtr value);
    void DeleteItem([In] ref Guid key);
    void DeleteAllItems();
    void SetUINT32([In] ref Guid key, int value);
    void SetUINT64([In] ref Guid key, long value);
    void SetDouble([In] ref Guid key, double value);
    void SetGUID([In] ref Guid key, [In] ref Guid value);
    void SetString([In] ref Guid key, [MarshalAs(UnmanagedType.LPWStr)] string value);
    void SetBlob([In] ref Guid key, IntPtr buffer, int size);
    void SetUnknown([In] ref Guid key, IntPtr unknown);
    void LockStore();
    void UnlockStore();
    void GetCount(out int count);
    void GetItemByIndex(int index, out Guid key, IntPtr value);
    void CopyAllItems(IMFAttributes destination);
}

[ComImport, Guid("44ae0fa8-ea31-4109-8d2e-4cae4997c555"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IMFMediaType
{
    void GetItem([In] ref Guid key, IntPtr value);
    void GetItemType([In] ref Guid key, out int type);
    void CompareItem([In] ref Guid key, IntPtr value, [MarshalAs(UnmanagedType.Bool)] out bool result);
    void Compare(IMFAttributes theirs, int matchType, [MarshalAs(UnmanagedType.Bool)] out bool result);
    void GetUINT32([In] ref Guid key, out int value);
    void GetUINT64([In] ref Guid key, out long value);
    void GetDouble([In] ref Guid key, out double value);
    void GetGUID([In] ref Guid key, out Guid value);
    void GetStringLength([In] ref Guid key, out int length);
    void GetString([In] ref Guid key, IntPtr value, int size, out int length);
    void GetAllocatedString([In] ref Guid key, out IntPtr value, out int length);
    void GetBlobSize([In] ref Guid key, out int size);
    void GetBlob([In] ref Guid key, IntPtr buffer, int size, out int blobSize);
    void GetAllocatedBlob([In] ref Guid key, out IntPtr buffer, out int size);
    void GetUnknown([In] ref Guid key, [In] ref Guid iid, out IntPtr unknown);
    void SetItem([In] ref Guid key, IntPtr value);
    void DeleteItem([In] ref Guid key);
    void DeleteAllItems();
    void SetUINT32([In] ref Guid key, int value);
    void SetUINT64([In] ref Guid key, long value);
    void SetDouble([In] ref Guid key, double value);
    void SetGUID([In] ref Guid key, [In] ref Guid value);
    void SetString([In] ref Guid key, [MarshalAs(UnmanagedType.LPWStr)] string value);
    void SetBlob([In] ref Guid key, IntPtr buffer, int size);
    void SetUnknown([In] ref Guid key, IntPtr unknown);
    void LockStore();
    void UnlockStore();
    void GetCount(out int count);
    void GetItemByIndex(int index, out Guid key, IntPtr value);
    void CopyAllItems(IMFAttributes destination);

    void GetMajorType(out Guid majorType);
    void IsCompressedFormat([MarshalAs(UnmanagedType.Bool)] out bool compressed);
    [PreserveSig] int IsEqual(IMFMediaType other, out int flags);
    void GetRepresentation(Guid representation, out IntPtr value);
    void FreeRepresentation(Guid representation, IntPtr value);
}

[ComImport, Guid("045FA593-8799-42b8-BC8D-8968C6453507"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IMFMediaBuffer
{
    void Lock(out IntPtr buffer, out int maxLength, out int currentLength);
    void Unlock();
    void GetCurrentLength(out int length);
    void SetCurrentLength(int length);
    void GetMaxLength(out int maxLength);
}

[ComImport, Guid("c40a00f2-b93a-4d80-ae8c-5a1c634f58e4"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IMFSample
{
    void GetItem([In] ref Guid key, IntPtr value);
    void GetItemType([In] ref Guid key, out int type);
    void CompareItem([In] ref Guid key, IntPtr value, [MarshalAs(UnmanagedType.Bool)] out bool result);
    void Compare(IMFAttributes theirs, int matchType, [MarshalAs(UnmanagedType.Bool)] out bool result);
    void GetUINT32([In] ref Guid key, out int value);
    void GetUINT64([In] ref Guid key, out long value);
    void GetDouble([In] ref Guid key, out double value);
    void GetGUID([In] ref Guid key, out Guid value);
    void GetStringLength([In] ref Guid key, out int length);
    void GetString([In] ref Guid key, IntPtr value, int size, out int length);
    void GetAllocatedString([In] ref Guid key, out IntPtr value, out int length);
    void GetBlobSize([In] ref Guid key, out int size);
    void GetBlob([In] ref Guid key, IntPtr buffer, int size, out int blobSize);
    void GetAllocatedBlob([In] ref Guid key, out IntPtr buffer, out int size);
    void GetUnknown([In] ref Guid key, [In] ref Guid iid, out IntPtr unknown);
    void SetItem([In] ref Guid key, IntPtr value);
    void DeleteItem([In] ref Guid key);
    void DeleteAllItems();
    void SetUINT32([In] ref Guid key, int value);
    void SetUINT64([In] ref Guid key, long value);
    void SetDouble([In] ref Guid key, double value);
    void SetGUID([In] ref Guid key, [In] ref Guid value);
    void SetString([In] ref Guid key, [MarshalAs(UnmanagedType.LPWStr)] string value);
    void SetBlob([In] ref Guid key, IntPtr buffer, int size);
    void SetUnknown([In] ref Guid key, IntPtr unknown);
    void LockStore();
    void UnlockStore();
    void GetCount(out int count);
    void GetItemByIndex(int index, out Guid key, IntPtr value);
    void CopyAllItems(IMFAttributes destination);

    void GetSampleFlags(out int flags);
    void SetSampleFlags(int flags);
    void GetSampleTime(out long time);
    void SetSampleTime(long time);
    void GetSampleDuration(out long duration);
    void SetSampleDuration(long duration);
    void GetBufferCount(out int count);
    void GetBufferByIndex(int index, out IMFMediaBuffer buffer);
    void ConvertToContiguousBuffer(out IMFMediaBuffer buffer);
    void AddBuffer(IMFMediaBuffer buffer);
    void RemoveBufferByIndex(int index);
    void RemoveAllBuffers();
    void GetTotalLength(out int length);
    void CopyToBuffer(IMFMediaBuffer buffer);
}

[ComImport, Guid("3137f1cd-fe5e-4805-a5d8-fb477448cb3d"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IMFSinkWriter
{
    void AddStream(IMFMediaType targetType, out int streamIndex);
    void SetInputMediaType(int streamIndex, IMFMediaType inputType, IMFAttributes? encodingParameters);
    void BeginWriting();
    void WriteSample(int streamIndex, IMFSample sample);
    void SendStreamTick(int streamIndex, long timestamp);
    void PlaceMarker(int streamIndex, IntPtr context);
    void NotifyEndOfSegment(int streamIndex);
    void Flush(int streamIndex);

    /// <summary>IMFSinkWriter::Finalize, renamed: C# reserves Finalize for destructors.</summary>
    void DoFinalize();

    void GetServiceForStream(int streamIndex, [In] ref Guid service, [In] ref Guid iid, out IntPtr obj);
    void GetStatistics(int streamIndex, IntPtr statistics);
}

[ComImport, Guid("70ae66f2-c809-4e4f-8915-bdcb406b7993"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IMFSourceReader
{
    void GetStreamSelection(int streamIndex, [MarshalAs(UnmanagedType.Bool)] out bool selected);
    void SetStreamSelection(int streamIndex, [MarshalAs(UnmanagedType.Bool)] bool selected);
    void GetNativeMediaType(int streamIndex, int mediaTypeIndex, out IMFMediaType mediaType);
    void GetCurrentMediaType(int streamIndex, out IMFMediaType mediaType);
    void SetCurrentMediaType(int streamIndex, IntPtr reserved, IMFMediaType mediaType);
    void SetCurrentPosition([In] ref Guid timeFormat, IntPtr position);

    /// <param name="sample">Null at the end of the stream, and for a gap.</param>
    void ReadSample(int streamIndex, int controlFlags, out int actualStreamIndex, out int streamFlags, out long timestamp, out IMFSample? sample);

    void Flush(int streamIndex);
    void GetServiceForStream(int streamIndex, [In] ref Guid service, [In] ref Guid iid, out IntPtr obj);
    void GetPresentationAttribute(int streamIndex, [In] ref Guid attribute, IntPtr value);
}

[ComImport, Guid("5BC8A76B-869A-46a3-9B03-FA218A66AEBE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IMFCollection
{
    void GetElementCount(out int count);
    void GetElement(int index, [MarshalAs(UnmanagedType.IUnknown)] out object element);
    void AddElement([MarshalAs(UnmanagedType.IUnknown)] object element);
    void RemoveElement(int index, [MarshalAs(UnmanagedType.IUnknown)] out object element);
    void InsertElementAt(int index, [MarshalAs(UnmanagedType.IUnknown)] object element);
    void RemoveAllElements();
}

internal static class MF
{
    private const int MfVersion = 0x00020070; // MF_SDK_VERSION << 16 | MF_API_VERSION
    private const int MfStartupNoSocket = 1;

    /// <summary>
    /// MFT_ENUM_FLAG_ALL (0x3F) without MFT_ENUM_FLAG_FIELDOFUSE (0x08), plus
    /// MFT_ENUM_FLAG_SORTANDFILTER (0x40), as Microsoft's transcoding samples enumerate encoders.
    /// Field-of-use encoders need an unlock this app never performs, so their types mustn't be offered.
    /// </summary>
    public const int EncoderEnumFlags = (0x3F & ~0x08) | 0x40;

    private static readonly object StartLock = new();
    private static bool _started;

    /// <summary>Starts Media Foundation for this process, once. It is never shut down; the process ending does that.</summary>
    public static void EnsureStarted()
    {
        lock (StartLock)
        {
            if (_started) return;
            Marshal.ThrowExceptionForHR(MFStartup(MfVersion, MfStartupNoSocket));
            _started = true;
        }
    }

    [DllImport("mfplat.dll", ExactSpelling = true)]
    private static extern int MFStartup(int version, int flags);

    [DllImport("mfplat.dll", ExactSpelling = true, PreserveSig = false)]
    public static extern void MFCreateMediaType(out IMFMediaType mediaType);

    [DllImport("mfplat.dll", ExactSpelling = true, PreserveSig = false)]
    public static extern void MFCreateAttributes(out IMFAttributes attributes, int initialSize);

    [DllImport("mfplat.dll", ExactSpelling = true, PreserveSig = false)]
    public static extern void MFCreateMemoryBuffer(int maxLength, out IMFMediaBuffer buffer);

    [DllImport("mfplat.dll", ExactSpelling = true, PreserveSig = false)]
    public static extern void MFCreateSample(out IMFSample sample);

    [DllImport("mf.dll", ExactSpelling = true, PreserveSig = false)]
    public static extern void MFTranscodeGetAudioOutputAvailableTypes(
        [In] ref Guid subType, int flags, IMFAttributes? codecConfig, out IMFCollection availableTypes);

    [DllImport("mfreadwrite.dll", ExactSpelling = true, PreserveSig = false)]
    public static extern void MFCreateSinkWriterFromURL(
        [MarshalAs(UnmanagedType.LPWStr)] string url, IntPtr byteStream, IMFAttributes? attributes, out IMFSinkWriter sinkWriter);

    /// <summary>Opens a file as an IMFByteStream.</summary>
    [DllImport("mfplat.dll", ExactSpelling = true, PreserveSig = false)]
    public static extern void MFCreateFile(int accessMode, int openMode, int flags,
        [MarshalAs(UnmanagedType.LPWStr)] string url, out IntPtr byteStream);

    /// <summary>MF_ACCESSMODE_WRITE.</summary>
    public const int AccessWrite = 2;

    /// <summary>MF_OPENMODE_DELETE_IF_EXIST.</summary>
    public const int OpenReplacing = 4;

    [DllImport("mfreadwrite.dll", ExactSpelling = true, PreserveSig = false)]
    public static extern void MFCreateSourceReaderFromURL(
        [MarshalAs(UnmanagedType.LPWStr)] string url, IMFAttributes? attributes, out IMFSourceReader sourceReader);

    /// <summary>MF_SOURCE_READER_FIRST_AUDIO_STREAM.</summary>
    public const int FirstAudioStream = unchecked((int)0xFFFFFFFD);

    /// <summary>MF_SOURCE_READER_ALL_STREAMS.</summary>
    public const int AllStreams = unchecked((int)0xFFFFFFFE);

    /// <summary>MF_SOURCE_READERF_ERROR, in ReadSample's stream flags.</summary>
    public const int ReadError = 0x1;

    /// <summary>MF_SOURCE_READERF_ENDOFSTREAM, in ReadSample's stream flags.</summary>
    public const int EndOfStream = 0x2;

    /// <summary>Releases a COM object now rather than whenever the GC gets to it.</summary>
    public static void Release(object? comObject)
    {
        if (comObject is not null && Marshal.IsComObject(comObject)) Marshal.FinalReleaseComObject(comObject);
    }
}
