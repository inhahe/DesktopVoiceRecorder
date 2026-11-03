using System.Buffers.Binary;

namespace VoiceRecorder.Encoders;

/// <summary>
/// Writes one logical Ogg bitstream (RFC 3533): packets are gathered into pages, each page carries
/// the granule position of the last packet it completes, and the first and last pages are flagged.
/// </summary>
/// <remarks>
/// Packets are never split across pages: a packet that wouldn't fit the current page's 255 lacing
/// values starts a new page. Opus packets are at most a few KB, so a page always holds whole packets.
/// </remarks>
public sealed class OggPageWriter(Stream output, uint serial)
{
    private const int MaxSegments = 255;

    private readonly List<byte> _segments = new(MaxSegments);
    private readonly MemoryStream _body = new();
    private long _granule;
    private uint _sequence;
    private bool _wroteFirstPage;
    private bool _ended;

    /// <summary>Packets waiting in the page being built.</summary>
    public int PendingPackets { get; private set; }

    /// <summary>
    /// Adds a packet to the page being built.
    /// </summary>
    /// <param name="packet">The packet's bytes.</param>
    /// <param name="granuleAfter">
    /// The stream's granule position at the end of this packet; the page takes it from the last
    /// packet it completes.
    /// </param>
    public void AddPacket(ReadOnlySpan<byte> packet, long granuleAfter)
    {
        if (_ended) throw new InvalidOperationException("The stream has ended.");
        var lacing = packet.Length / 255 + 1;
        if (lacing > MaxSegments) throw new ArgumentException("Packet too large for one page.", nameof(packet));
        if (_segments.Count + lacing > MaxSegments) FlushPage();

        for (var i = 0; i < packet.Length / 255; i++) _segments.Add(255);
        _segments.Add((byte)(packet.Length % 255));
        _body.Write(packet);
        _granule = granuleAfter;
        PendingPackets++;
    }

    /// <summary>
    /// Writes the page being built, if it has anything in it. With <paramref name="endOfStream"/>,
    /// marks it as the last page (writing an empty one if nothing is pending), after which no more
    /// packets may be added.
    /// </summary>
    public void FlushPage(bool endOfStream = false)
    {
        if (_ended) return;
        if (_segments.Count == 0 && !endOfStream) return;

        byte flags = 0;
        if (!_wroteFirstPage) flags |= 0x02; // beginning of stream
        if (endOfStream) flags |= 0x04;

        var headerLength = 27 + _segments.Count;
        var page = new byte[headerLength + (int)_body.Length];
        var s = page.AsSpan();
        "OggS"u8.CopyTo(s);
        s[4] = 0; // version
        s[5] = flags;
        BinaryPrimitives.WriteInt64LittleEndian(s[6..], _granule);
        BinaryPrimitives.WriteUInt32LittleEndian(s[14..], serial);
        BinaryPrimitives.WriteUInt32LittleEndian(s[18..], _sequence++);
        // Bytes 22-25 hold the CRC, computed over the page with them zeroed.
        s[26] = (byte)_segments.Count;
        for (var i = 0; i < _segments.Count; i++) s[27 + i] = _segments[i];
        _body.GetBuffer().AsSpan(0, (int)_body.Length).CopyTo(s[headerLength..]);
        BinaryPrimitives.WriteUInt32LittleEndian(s[22..], Crc(page));

        output.Write(page);
        _wroteFirstPage = true;
        _segments.Clear();
        _body.SetLength(0);
        PendingPackets = 0;
        if (endOfStream) _ended = true;
    }

    private static readonly uint[] CrcTable = BuildCrcTable();

    private static uint[] BuildCrcTable()
    {
        var table = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            var r = i << 24;
            for (var j = 0; j < 8; j++) r = (r & 0x80000000) != 0 ? (r << 1) ^ 0x04C11DB7 : r << 1;
            table[i] = r;
        }
        return table;
    }

    /// <summary>Ogg's CRC-32: polynomial 0x04C11DB7, not reflected, initial value and final XOR of 0.</summary>
    public static uint Crc(ReadOnlySpan<byte> data)
    {
        uint crc = 0;
        foreach (var b in data) crc = (crc << 8) ^ CrcTable[((crc >> 24) ^ b) & 0xFF];
        return crc;
    }
}
