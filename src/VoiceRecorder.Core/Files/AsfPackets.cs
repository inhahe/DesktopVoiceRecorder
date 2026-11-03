using System.Buffers.Binary;

namespace VoiceRecorder.Files;

/// <summary>
/// The length of a WMA (ASF) file from its packets, and a view of it Media Foundation can seek in:
/// for one cut off mid-recording, whose header still holds the placeholder written at the start
/// (no length, no packet count, the broadcast flag set). Media Foundation plays such a file but
/// reports it as 0 long and can't seek in it.
/// </summary>
/// <remarks>
/// ASF data is a run of packets of one fixed size after the header. Each packet's payloads carry
/// the presentation time of their media object, in milliseconds counted from the preroll, and the
/// packet its duration; so the audio ends where the last whole packet's object does.
/// </remarks>
internal static class AsfPackets
{
    private static readonly Guid HeaderObject = new("75B22630-668E-11CF-A6D9-00AA0062CE6C");
    private static readonly Guid FilePropertiesObject = new("8CABDCA1-A947-11CF-8EE4-00C00C205365");
    private static readonly Guid DataObject = new("75B22636-668E-11CF-A6D9-00AA0062CE6C");

    /// <summary>Size of the Data Object's own header: the packets start this far into it.</summary>
    private const int DataObjectHeader = 50;

    /// <summary>Packets looked back over for one that reads: a crash can leave the last ones zeros.</summary>
    private const int LookBack = 64;

    /// <summary>Larger packets than any writer uses (Media Foundation's are a few KB): a damaged header.</summary>
    private const uint MaxPacketSize = 1 << 20;

    /// <summary>File Properties flags: the file can be seeked in (and isn't a live broadcast).</summary>
    private const uint Seekable = 2;

    /// <summary>
    /// What a scan found. <see cref="Prefix"/> is the header and the Data Object's own header as they
    /// are on disk; <see cref="Packets"/> counts the packets up to the last one that reads, and the
    /// times are where that packet's media ends (presented, and sent), in ms, preroll included.
    /// </summary>
    private sealed record Scan(byte[] Prefix, int FilePropertiesAt, uint PacketSize, ulong Preroll, long Packets, long PresentedEnd, long SentEnd)
    {
        /// <summary>Where the last packet that reads ends: what a player should treat as the file's end.</summary>
        public long End => Prefix.Length + Packets * PacketSize;
    }

    /// <summary>
    /// How long the audio in <paramref name="path"/>'s whole packets plays; null when it isn't ASF
    /// with fixed-size packets, or no packet reads.
    /// </summary>
    public static TimeSpan? Duration(string path)
    {
        using var f = Open(path);
        return Read(f) is { } scan ? TimeSpan.FromMilliseconds(Math.Max(0, scan.PresentedEnd - (long)scan.Preroll)) : null;
    }

    /// <summary>
    /// <paramref name="path"/> as it would be had its take been finished: read-only, its header
    /// giving the length, packet count and size of the data that is there, and saying it can be
    /// seeked in; it ends after the last packet that reads. The file itself is left as it is. Null
    /// when it isn't ASF with fixed-size packets, or no packet reads.
    /// </summary>
    public static Stream? OpenRepaired(string path)
    {
        var f = Open(path);
        try
        {
            if (Read(f) is not { } scan)
            {
                f.Dispose();
                return null;
            }
            var prefix = scan.Prefix.AsSpan();
            var o = prefix[scan.FilePropertiesAt..];
            BinaryPrimitives.WriteInt64LittleEndian(o[40..], scan.End); // file size
            BinaryPrimitives.WriteInt64LittleEndian(o[56..], scan.Packets);
            BinaryPrimitives.WriteInt64LittleEndian(o[64..], scan.PresentedEnd * TimeSpan.TicksPerMillisecond); // play duration
            BinaryPrimitives.WriteInt64LittleEndian(o[72..], scan.SentEnd * TimeSpan.TicksPerMillisecond); // send duration
            BinaryPrimitives.WriteUInt32LittleEndian(o[88..], Seekable);
            var data = prefix[^DataObjectHeader..];
            BinaryPrimitives.WriteInt64LittleEndian(data[16..], DataObjectHeader + scan.Packets * scan.PacketSize);
            BinaryPrimitives.WriteInt64LittleEndian(data[40..], scan.Packets);
            return new PatchedFile(f, scan.Prefix, scan.End);
        }
        catch
        {
            f.Dispose();
            throw;
        }
    }

    private static FileStream Open(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

    private static Scan? Read(FileStream f)
    {
        Span<byte> top = stackalloc byte[30];
        if (f.Length < top.Length) return null;
        f.Position = 0;
        f.ReadExactly(top);
        if (new Guid(top[..16]) != HeaderObject) return null;
        var headerSize = BinaryPrimitives.ReadInt64LittleEndian(top[16..]);
        if (headerSize < top.Length || headerSize > f.Length - DataObjectHeader || headerSize > 1 << 24) return null;

        var prefix = new byte[headerSize + DataObjectHeader];
        f.Position = 0;
        f.ReadExactly(prefix);
        if (FileProperties(prefix.AsSpan(0, (int)headerSize)) is not { } properties) return null;
        var (at, packetSize, preroll) = properties;
        var data = prefix.AsSpan((int)headerSize);
        if (new Guid(data[..16]) != DataObject) return null;

        // A finished file says where its packets end (an index may follow); a cut-off one still says none.
        var declared = BinaryPrimitives.ReadInt64LittleEndian(data[16..]);
        var end = declared > DataObjectHeader ? Math.Min(headerSize + declared, f.Length) : f.Length;
        var whole = (end - prefix.Length) / packetSize;
        // The size comes from the file: allocate for it only when a packet that size is there.
        if (whole <= 0 || packetSize > MaxPacketSize) return null;

        var packet = new byte[packetSize];
        for (var k = whole - 1; k >= 0 && k >= whole - LookBack; k--)
        {
            f.Position = prefix.Length + k * packetSize;
            f.ReadExactly(packet);
            if (EndOf(packet) is { } ends)
                return new Scan(prefix, at, packetSize, preroll, k + 1, ends.Presented, ends.Sent);
        }
        return null;
    }

    /// <summary>
    /// The File Properties Object: where it starts in <paramref name="header"/>, the fixed packet
    /// size and the preroll (ms). Null if it is absent or the packets vary in size.
    /// </summary>
    private static (int At, uint PacketSize, ulong Preroll)? FileProperties(ReadOnlySpan<byte> header)
    {
        var count = BinaryPrimitives.ReadUInt32LittleEndian(header[24..]);
        var at = 30;
        for (var i = 0; i < count && at + 24 <= header.Length; i++)
        {
            var size = BinaryPrimitives.ReadInt64LittleEndian(header[(at + 16)..]);
            if (size < 24 || size > header.Length - at) return null;
            if (new Guid(header.Slice(at, 16)) == FilePropertiesObject && size >= 104)
            {
                var o = header.Slice(at, (int)size);
                var preroll = BinaryPrimitives.ReadUInt64LittleEndian(o[80..]);
                var min = BinaryPrimitives.ReadUInt32LittleEndian(o[92..]);
                var max = BinaryPrimitives.ReadUInt32LittleEndian(o[96..]);
                return min == max && min > 0 ? (at, min, preroll) : null;
            }
            at += (int)size;
        }
        return null;
    }

    /// <summary>
    /// Where the media in one packet ends, in milliseconds, preroll included: presented (the latest
    /// presentation time among its payloads plus the packet's duration) and sent (its send time plus
    /// its duration). Null for bytes that don't read as a packet (zeros a crash left, say). Read on
    /// the last packet on disk, a last object that goes on in a packet never written never decodes,
    /// so the audio ends where that object would have begun: its presentation time, audio objects
    /// following one another without gaps. (Media Foundation's writer puts each object in a packet
    /// of its own, but others split them.)
    /// </summary>
    internal static (long Presented, long Sent)? EndOf(ReadOnlySpan<byte> p)
    {
        try
        {
            var i = 0;
            var flags = p[i++];
            if ((flags & 0x80) != 0)
            {
                // Error correction data: its length in the low bits, when its length type is 00.
                if ((flags & 0x60) != 0) return null;
                i += flags & 0x0F;
                flags = p[i++];
            }
            var multiple = (flags & 0x01) != 0;
            int sequenceType = (flags >> 1) & 3, paddingType = (flags >> 3) & 3, lengthType = (flags >> 5) & 3;
            var properties = p[i++];
            int replicatedType = properties & 3, offsetType = (properties >> 2) & 3, objectType = (properties >> 4) & 3;
            if ((properties >> 6) != 1) return null; // the stream number is always one byte

            var packetLength = Field(p, ref i, lengthType);
            Field(p, ref i, sequenceType);
            var padding = Field(p, ref i, paddingType);
            var sendTime = BinaryPrimitives.ReadUInt32LittleEndian(p[i..]);
            i += 4;
            var duration = BinaryPrimitives.ReadUInt16LittleEndian(p[i..]);
            i += 2;
            var bodyEnd = (packetLength > 0 ? (int)Math.Min(packetLength, p.Length) : p.Length) - (int)padding;

            var payloads = 1;
            var payloadLengthType = 0;
            if (multiple)
            {
                payloads = p[i] & 0x3F;
                payloadLengthType = (p[i] >> 6) & 3;
                i++;
            }
            long? latest = null;
            var lastComplete = false;
            long lastTime = 0;
            for (var k = 0; k < payloads; k++)
            {
                if ((p[i++] & 0x7F) == 0) return null; // stream 0 doesn't exist
                Field(p, ref i, objectType);
                var offset = Field(p, ref i, offsetType);
                var replicated = (int)Field(p, ref i, replicatedType);
                long time;
                long objectSize = -1; // -1: compressed payloads, whole objects every one
                if (replicated >= 8)
                {
                    objectSize = BinaryPrimitives.ReadUInt32LittleEndian(p[i..]);
                    time = BinaryPrimitives.ReadUInt32LittleEndian(p[(i + 4)..]);
                }
                else if (replicated == 1) time = offset; // compressed payloads: the offset field holds the time
                else return null;
                i += replicated;
                var length = multiple ? (int)Field(p, ref i, payloadLengthType) : bodyEnd - i;
                if (length < 0 || i + length > bodyEnd) return null;
                i += length;
                latest = Math.Max(latest ?? 0, time);
                lastComplete = objectSize < 0 || offset + length >= objectSize;
                lastTime = time;
            }
            if (latest is not { } t) return null;
            return lastComplete ? (t + duration, sendTime + duration) : (lastTime, sendTime + duration);
        }
        catch (Exception e) when (e is ArgumentOutOfRangeException or IndexOutOfRangeException)
        {
            return null; // a field runs past the packet
        }
    }

    /// <summary>A field of the size its 2-bit length type gives: none, a byte, a word or a dword.</summary>
    private static long Field(ReadOnlySpan<byte> p, ref int i, int type)
    {
        long value;
        switch (type)
        {
            case 0: return 0;
            case 1: value = p[i]; i += 1; break;
            case 2: value = BinaryPrimitives.ReadUInt16LittleEndian(p[i..]); i += 2; break;
            default: value = BinaryPrimitives.ReadUInt32LittleEndian(p[i..]); i += 4; break;
        }
        return value;
    }

    /// <summary>
    /// A file read through a replacement for its first bytes, and ending early. Read-only; reads are
    /// serialised, as Media Foundation may make them from its own threads.
    /// </summary>
    private sealed class PatchedFile(FileStream file, byte[] prefix, long length) : Stream
    {
        private readonly Lock _lock = new();
        private long _position;

        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => length;

        public override long Position
        {
            get { lock (_lock) return _position; }
            set => Seek(value, SeekOrigin.Begin);
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            lock (_lock)
            {
                var count = (int)Math.Min(buffer.Length, Math.Max(0, length - _position));
                var done = 0;
                if (_position < prefix.Length && count > 0)
                {
                    done = (int)Math.Min(count, prefix.Length - _position);
                    prefix.AsSpan((int)_position, done).CopyTo(buffer);
                }
                if (done < count)
                {
                    file.Position = _position + done;
                    file.ReadExactly(buffer[done..count]);
                    done = count;
                }
                _position += done;
                return done;
            }
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            lock (_lock)
            {
                var to = origin switch
                {
                    SeekOrigin.Begin => offset,
                    SeekOrigin.Current => _position + offset,
                    _ => length + offset,
                };
                ArgumentOutOfRangeException.ThrowIfNegative(to, nameof(offset));
                return _position = to;
            }
        }

        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing) file.Dispose();
            base.Dispose(disposing);
        }
    }
}
