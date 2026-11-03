using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

// The Android app's launcher icon: Material's 24-unit microphone in white on its indigo (#3F51B5),
// here on a rounded square, rendered at every size Windows asks an .ico for and packed as PNGs.
var mic = Geometry.Parse("M12,14c1.66,0 3,-1.34 3,-3V5c0,-1.66 -1.34,-3 -3,-3S9,3.34 9,5v6c0,1.66 1.34,3 3,3zM17,11c0,2.76 -2.24,5 -5,5s-5,-2.24 -5,-5H5c0,3.53 2.61,6.43 6,6.92V21h2v-3.08c3.39,-0.49 6,-3.39 6,-6.92h-2z");
var indigo = new SolidColorBrush(Color.FromRgb(0x3F, 0x51, 0xB5));
int[] sizes = [16, 20, 24, 32, 40, 48, 64, 128, 256];
var pngs = new List<byte[]>();
foreach (var size in sizes)
{
    var visual = new DrawingVisual();
    using (var dc = visual.RenderOpen())
    {
        var radius = size * 0.22;
        dc.DrawRoundedRectangle(indigo, null, new Rect(0, 0, size, size), radius, radius);
        // The glyph fills ~70% of the tile (a little more at the smallest sizes, to stay legible).
        var scale = size * (size <= 24 ? 0.80 : 0.70) / 24.0;
        var offset = (size - 24 * scale) / 2;
        dc.PushTransform(new MatrixTransform(scale, 0, 0, scale, offset, offset));
        dc.DrawGeometry(Brushes.White, null, mic);
        dc.Pop();
    }
    var bitmap = new RenderTargetBitmap(size, size, 96, 96, PixelFormats.Pbgra32);
    bitmap.Render(visual);
    var encoder = new PngBitmapEncoder();
    encoder.Frames.Add(BitmapFrame.Create(bitmap));
    using var ms = new MemoryStream();
    encoder.Save(ms);
    pngs.Add(ms.ToArray());
}

var output = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src", "VoiceRecorder", "Assets", "VoiceRecorder.ico"));
using (var f = new BinaryWriter(File.Create(output)))
{
    f.Write((ushort)0); f.Write((ushort)1); f.Write((ushort)sizes.Length);
    var offset = 6 + 16 * sizes.Length;
    for (var i = 0; i < sizes.Length; i++)
    {
        f.Write((byte)(sizes[i] >= 256 ? 0 : sizes[i]));
        f.Write((byte)(sizes[i] >= 256 ? 0 : sizes[i]));
        f.Write((byte)0); f.Write((byte)0);
        f.Write((ushort)1); f.Write((ushort)32);
        f.Write(pngs[i].Length); f.Write(offset);
        offset += pngs[i].Length;
    }
    foreach (var png in pngs) f.Write(png);
}
Console.WriteLine($"Wrote {output}");
