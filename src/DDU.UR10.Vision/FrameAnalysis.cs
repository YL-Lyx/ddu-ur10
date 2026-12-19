using DDU.UR10.Vision.Imaging;

namespace DDU.UR10.Vision;

/// <summary>
/// Per-frame numbers the hub needs: sharpness (to pick frames that are not blurred) and a small
/// grey image to measure how much the picture changed. Same definitions as phone_vision/hub.py.
/// </summary>
internal static class FrameAnalysis
{
    public const int SmallWidth = 96, SmallHeight = 72;
    public const int MaxSide = 4096;
    private const int SharpSide = 240;

    public readonly record struct Result(int Width, int Height, double Sharpness, float[] Small);

    /// <summary>Width and height from the JPEG header, or null if it is not a baseline/progressive JPEG.</summary>
    public static (int Width, int Height)? ReadJpegSize(ReadOnlySpan<byte> jpeg)
    {
        if (jpeg.Length < 4 || jpeg[0] != 0xFF || jpeg[1] != 0xD8) return null;
        int i = 2;
        while (i + 4 <= jpeg.Length)
        {
            if (jpeg[i] != 0xFF) return null;
            byte marker = jpeg[i + 1];
            if (marker == 0xFF) { i++; continue; }
            if (marker == 0xD8 || (marker >= 0xD0 && marker <= 0xD7) || marker == 0x01) { i += 2; continue; }
            int length = jpeg[i + 2] << 8 | jpeg[i + 3];
            if (length < 2) return null;
            bool startOfFrame = marker >= 0xC0 && marker <= 0xCF && marker != 0xC4 && marker != 0xC8 && marker != 0xCC;
            if (startOfFrame)
            {
                if (i + 9 > jpeg.Length) return null;
                int height = jpeg[i + 5] << 8 | jpeg[i + 6];
                int width = jpeg[i + 7] << 8 | jpeg[i + 8];
                return width > 0 && height > 0 ? (width, height) : null;
            }
            i += 2 + length;
        }
        return null;
    }

    /// <summary>Decodes the JPEG and computes sharpness and the small change image. Throws on bad input.</summary>
    public static Result Analyze(byte[] jpeg)
    {
        var size = ReadJpegSize(jpeg) ?? throw new InvalidDataException("not a JPEG");
        if (Math.Max(size.Width, size.Height) > MaxSide) throw new InvalidDataException("image too large");

        if (Math.Min(size.Width, size.Height) < 8) throw new InvalidDataException("image too small");
        var g = ImageCodec.Greys(jpeg, (w, h) =>
        {
            double k = SharpSide / (double)Math.Max(w, h);
            return (Math.Max(1, (int)Math.Round(w * k)), Math.Max(1, (int)Math.Round(h * k)));
        }, SmallWidth, SmallHeight);
        double sharpness = LaplacianVariance(g.First, g.FirstWidth, g.FirstHeight);

        float[] small = g.Second;
        small = Blur3(small, SmallWidth, SmallHeight);
        float mean = small.Average();
        for (int i = 0; i < small.Length; i++) small[i] -= mean;
        return new Result(g.Width, g.Height, sharpness, small);
    }

    /// <summary>Share of the picture that changed between two small images, 0 to 1.</summary>
    public static double ChangeScore(float[] a, float[] b)
    {
        int changed = 0;
        for (int i = 0; i < a.Length; i++)
            if (Math.Abs(a[i] - b[i]) > 18f) changed++;
        return changed / (double)a.Length;
    }

    /// <summary>Re-encodes the JPEG so its longer side is at most <paramref name="maxSide"/>.</summary>
    public static (byte[] Jpeg, int Width, int Height) Shrink(byte[] jpeg, int width, int height, int maxSide)
    {
        if (Math.Max(width, height) <= maxSide) return (jpeg, width, height);
        double k = maxSide / (double)Math.Max(width, height);
        int w = Math.Max(1, (int)Math.Round(width * k)), h = Math.Max(1, (int)Math.Round(height * k));
        return (ImageCodec.Resize(jpeg, w, h, 82), w, h);
    }

    private static int Reflect(int i, int n) => i < 0 ? Math.Min(-i, n - 1) : i >= n ? Math.Max(2 * n - i - 2, 0) : i;

    /// <summary>Variance of the 4-neighbour Laplacian (OpenCV Laplacian, ksize 1, border reflect 101).</summary>
    private static double LaplacianVariance(float[] g, int w, int h)
    {
        double sum = 0, sumSq = 0;
        for (int y = 0; y < h; y++)
        for (int x = 0; x < w; x++)
        {
            double v = g[Reflect(y - 1, h) * w + x] + g[Reflect(y + 1, h) * w + x]
                       + g[y * w + Reflect(x - 1, w)] + g[y * w + Reflect(x + 1, w)] - 4.0 * g[y * w + x];
            sum += v;
            sumSq += v * v;
        }
        int n = w * h;
        double mean = sum / n;
        return Math.Max(0, sumSq / n - mean * mean);
    }

    /// <summary>3x3 Gaussian blur with kernel [1 2 1]/4 per axis (OpenCV GaussianBlur 3x3, sigma 0).</summary>
    private static float[] Blur3(float[] g, int w, int h)
    {
        var tmp = new float[g.Length];
        var result = new float[g.Length];
        for (int y = 0; y < h; y++)
        for (int x = 0; x < w; x++)
            tmp[y * w + x] = 0.25f * g[y * w + Reflect(x - 1, w)] + 0.5f * g[y * w + x] + 0.25f * g[y * w + Reflect(x + 1, w)];
        for (int y = 0; y < h; y++)
        for (int x = 0; x < w; x++)
            result[y * w + x] = 0.25f * tmp[Reflect(y - 1, h) * w + x] + 0.5f * tmp[y * w + x] + 0.25f * tmp[Reflect(y + 1, h) * w + x];
        return result;
    }
}
