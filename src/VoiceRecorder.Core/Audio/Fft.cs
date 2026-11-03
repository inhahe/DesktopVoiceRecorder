namespace VoiceRecorder.Audio;

/// <summary>Dependency-free in-place radix-2 FFT.</summary>
public static class Fft
{
    /// <summary>
    /// Transforms <paramref name="re"/> / <paramref name="im"/> in place. <paramref name="n"/> must
    /// be a power of two no larger than either array.
    /// </summary>
    public static void Transform(float[] re, float[] im, int n)
    {
        if (n < 2 || (n & (n - 1)) != 0) throw new ArgumentException("n must be a power of two", nameof(n));

        // Bit-reversal permutation.
        for (int i = 1, j = 0; i < n; i++)
        {
            var bit = n >> 1;
            for (; (j & bit) != 0; bit >>= 1) j ^= bit;
            j ^= bit;
            if (i < j)
            {
                (re[i], re[j]) = (re[j], re[i]);
                (im[i], im[j]) = (im[j], im[i]);
            }
        }

        for (var len = 2; len <= n; len <<= 1)
        {
            var angle = -2.0 * Math.PI / len;
            var wRe = (float)Math.Cos(angle);
            var wIm = (float)Math.Sin(angle);
            for (var start = 0; start < n; start += len)
            {
                float curRe = 1f, curIm = 0f;
                var half = len / 2;
                for (var k = 0; k < half; k++)
                {
                    var a = start + k;
                    var b = a + half;
                    var tRe = re[b] * curRe - im[b] * curIm;
                    var tIm = re[b] * curIm + im[b] * curRe;
                    re[b] = re[a] - tRe;
                    im[b] = im[a] - tIm;
                    re[a] += tRe;
                    im[a] += tIm;
                    var nextRe = curRe * wRe - curIm * wIm;
                    curIm = curRe * wIm + curIm * wRe;
                    curRe = nextRe;
                }
            }
        }
    }
}
