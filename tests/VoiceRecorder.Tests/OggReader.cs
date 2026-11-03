using System.Buffers.Binary;
using VoiceRecorder.Encoders;

namespace VoiceRecorder.Tests;

/// <summary>A minimal Ogg demuxer for checking what <see cref="OggPageWriter"/> wrote.</summary>
internal static class OggReader
{
    public sealed record Page(byte Flags, long Granule, uint Serial, uint Sequence, bool CrcOk, List<byte[]> Packets);

    /// <summary>Where a page is, what it is flagged and its granule, without joining packets.</summary>
    public sealed record RawPage(int Offset, int Length, byte Flags, long Granule);

    /// <summary>The pages of <paramref name="file"/> as they lie, for files that split packets across pages too.</summary>
    public static List<RawPage> ReadRawPages(byte[] file)
    {
        var pages = new List<RawPage>();
        var o = 0;
        while (o + 27 <= file.Length)
        {
            Assert.Equal("OggS", System.Text.Encoding.ASCII.GetString(file, o, 4));
            int segments = file[o + 26];
            var length = 27 + segments + file.AsSpan(o + 27, segments).ToArray().Sum(b => b);
            pages.Add(new RawPage(o, length, file[o + 5], BinaryPrimitives.ReadInt64LittleEndian(file.AsSpan(o + 6))));
            o += length;
        }
        return pages;
    }

    public static List<Page> ReadPages(byte[] file)
    {
        var pages = new List<Page>();
        var o = 0;
        while (o + 27 <= file.Length)
        {
            Assert.Equal("OggS", System.Text.Encoding.ASCII.GetString(file, o, 4));
            var flags = file[o + 5];
            var granule = BinaryPrimitives.ReadInt64LittleEndian(file.AsSpan(o + 6));
            var serial = BinaryPrimitives.ReadUInt32LittleEndian(file.AsSpan(o + 14));
            var seq = BinaryPrimitives.ReadUInt32LittleEndian(file.AsSpan(o + 18));
            var crc = BinaryPrimitives.ReadUInt32LittleEndian(file.AsSpan(o + 22));
            int segments = file[o + 26];
            var lacing = file.AsSpan(o + 27, segments).ToArray();
            var bodyLength = lacing.Sum(b => b);
            var pageLength = 27 + segments + bodyLength;

            var copy = file.AsSpan(o, pageLength).ToArray();
            copy[22] = copy[23] = copy[24] = copy[25] = 0;
            var crcOk = OggPageWriter.Crc(copy) == crc;

            var packets = new List<byte[]>();
            var body = o + 27 + segments;
            var current = new List<byte>();
            foreach (var l in lacing)
            {
                current.AddRange(file.AsSpan(body, l).ToArray());
                body += l;
                if (l < 255)
                {
                    packets.Add(current.ToArray());
                    current.Clear();
                }
            }
            Assert.Empty(current); // this writer never continues a packet onto the next page
            pages.Add(new Page(flags, granule, serial, seq, crcOk, packets));
            o += pageLength;
        }
        Assert.Equal(file.Length, o);
        return pages;
    }
}
