using System.Buffers.Binary;
using System.Text;

namespace VoiceRecorder.Files;

/// <summary>
/// The length of a fragmented MP4 from its fragments: for an .m4a cut off mid-recording, whose
/// header was never told its length. Media Foundation plays such a file but reports it as 0 long.
/// </summary>
internal static class Mp4Fragments
{
    /// <summary>
    /// The audio in the whole fragments of the first track of <paramref name="path"/> (a fragment
    /// counts once its samples, the mdat after it, are all on disk); null if it has none.
    /// </summary>
    /// <summary>Whether <paramref name="path"/> is an MP4 in fragments (it has a top-level moof): plain-MP4-only players can't read it.</summary>
    public static bool IsFragmented(string path)
    {
        using var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 12);
        Span<byte> header = stackalloc byte[16];
        long offset = 0;
        while (offset + 8 <= f.Length)
        {
            f.Position = offset;
            f.ReadExactly(header[..8]);
            long size = BinaryPrimitives.ReadUInt32BigEndian(header);
            if (Encoding.ASCII.GetString(header.Slice(4, 4)) == "moof") return true;
            if (size == 1)
            {
                if (offset + 16 > f.Length) return false;
                f.ReadExactly(header[8..16]);
                size = (long)BinaryPrimitives.ReadUInt64BigEndian(header[8..]);
            }
            if (size < 8) return false; // 0 runs to the end of the file; anything else is damage
            offset += size;
        }
        return false;
    }

    public static TimeSpan? Duration(string path)
    {
        using var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16);
        var track = new Track();
        long total = 0, pending = 0;
        var fragments = 0;
        var header = new byte[16];
        long offset = 0;
        while (offset + 8 <= f.Length)
        {
            f.Position = offset;
            f.ReadExactly(header, 0, 8);
            long size = BinaryPrimitives.ReadUInt32BigEndian(header);
            var type = Encoding.ASCII.GetString(header, 4, 4);
            var headerLength = 8;
            if (size == 1)
            {
                if (offset + 16 > f.Length) break;
                f.ReadExactly(header, 8, 8);
                size = (long)BinaryPrimitives.ReadUInt64BigEndian(header.AsSpan(8));
                headerLength = 16;
            }
            else if (size == 0)
            {
                size = f.Length - offset; // to the end of the file
            }
            if (size < headerLength || offset + size > f.Length) break; // cut off: the box isn't whole

            if (type is "moov" or "moof")
            {
                if (size > 16 << 20) return null; // no header of an audio file is this big
                var body = new byte[size - headerLength];
                f.ReadExactly(body);
                if (type == "moov") ReadMovie(body, track);
                else pending = FragmentDuration(body, track);
            }
            else if (type == "mdat" && pending > 0)
            {
                total += pending; // the fragment's samples are all here
                pending = 0;
                fragments++;
            }
            offset += size;
        }
        return track.Timescale > 0 && fragments > 0 ? TimeSpan.FromSeconds((double)total / track.Timescale) : null;
    }

    private sealed class Track
    {
        public uint Id;
        public uint Timescale;
        public uint DefaultDuration; // trex: for fragments that give neither per-sample nor default durations
    }

    /// <summary>The boxes directly inside <paramref name="data"/>[<paramref name="start"/>..<paramref name="end"/>), as (type, body start, body end).</summary>
    private static List<(string Type, int Start, int End)> Children(byte[] data, int start, int end)
    {
        var boxes = new List<(string, int, int)>();
        var o = start;
        while (o + 8 <= end)
        {
            var size = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(o));
            if (size < 8 || o + size > end) break;
            boxes.Add((Encoding.ASCII.GetString(data, o + 4, 4), o + 8, (int)(o + size)));
            o += (int)size;
        }
        return boxes;
    }

    /// <summary>The first track's ID and timescale, and its default sample duration for fragments.</summary>
    private static void ReadMovie(byte[] moov, Track track)
    {
        var children = Children(moov, 0, moov.Length);
        foreach (var (type, start, end) in children)
        {
            if (type != "trak" || track.Timescale != 0) continue;
            foreach (var (t, s, e) in Children(moov, start, end))
            {
                if (t == "tkhd" && e - s >= 24)
                    track.Id = BinaryPrimitives.ReadUInt32BigEndian(moov.AsSpan(s + (moov[s] == 1 ? 20 : 12)));
                if (t != "mdia") continue;
                foreach (var (mt, ms, me) in Children(moov, s, e))
                {
                    if (mt == "mdhd" && me - ms >= 24)
                        track.Timescale = BinaryPrimitives.ReadUInt32BigEndian(moov.AsSpan(ms + (moov[ms] == 1 ? 20 : 12)));
                }
            }
        }
        foreach (var (type, start, end) in children)
        {
            if (type != "mvex") continue;
            foreach (var (t, s, e) in Children(moov, start, end))
            {
                if (t != "trex" || e - s < 24) continue;
                if (track.Id == 0 || BinaryPrimitives.ReadUInt32BigEndian(moov.AsSpan(s + 4)) == track.Id)
                    track.DefaultDuration = BinaryPrimitives.ReadUInt32BigEndian(moov.AsSpan(s + 12));
            }
        }
    }

    /// <summary>The duration, in the track's timescale, of the track's samples in one moof.</summary>
    private static long FragmentDuration(byte[] moof, Track track)
    {
        long total = 0;
        foreach (var (type, start, end) in Children(moof, 0, moof.Length))
        {
            if (type != "traf") continue;
            var defaultDuration = track.DefaultDuration;
            var mine = true;
            foreach (var (t, s, e) in Children(moof, start, end))
            {
                if (t == "tfhd" && e - s >= 8)
                {
                    var flags = BinaryPrimitives.ReadUInt32BigEndian(moof.AsSpan(s)) & 0xFFFFFF;
                    mine = track.Id == 0 || BinaryPrimitives.ReadUInt32BigEndian(moof.AsSpan(s + 4)) == track.Id;
                    var o = s + 8;
                    if ((flags & 0x1) != 0) o += 8; // base data offset
                    if ((flags & 0x2) != 0) o += 4; // sample description index
                    if ((flags & 0x8) != 0 && o + 4 <= e) defaultDuration = BinaryPrimitives.ReadUInt32BigEndian(moof.AsSpan(o));
                }
                else if (t == "trun" && mine && e - s >= 8)
                {
                    var flags = BinaryPrimitives.ReadUInt32BigEndian(moof.AsSpan(s)) & 0xFFFFFF;
                    var count = BinaryPrimitives.ReadUInt32BigEndian(moof.AsSpan(s + 4));
                    var o = s + 8;
                    if ((flags & 0x1) != 0) o += 4; // data offset
                    if ((flags & 0x4) != 0) o += 4; // first sample's flags
                    if ((flags & 0x100) == 0)
                    {
                        total += count * (long)defaultDuration;
                        continue;
                    }
                    var stride = 4 * (1 + ((flags & 0x200) != 0 ? 1 : 0) + ((flags & 0x400) != 0 ? 1 : 0) + ((flags & 0x800) != 0 ? 1 : 0));
                    for (var i = 0; i < count && o + 4 <= e; i++, o += stride) total += BinaryPrimitives.ReadUInt32BigEndian(moof.AsSpan(o));
                }
            }
        }
        return total;
    }
}
