using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace DDU.UR10.Vision.Imaging;

/// <summary>A decoded picture: 8-bit RGB, row-major, 3 bytes per pixel.</summary>
public sealed class RgbImage
{
    static readonly ConditionalWeakTable<CameraFrame, RgbImage> Decoded = new();

    public RgbImage(int width, int height, byte[] rgb)
    {
        if (rgb.Length != width * height * 3) throw new ArgumentException("RGB data does not match the size.");
        Width = width; Height = height; Rgb = rgb;
    }

    public int Width { get; }
    public int Height { get; }
    public byte[] Rgb { get; }

    /// <summary>The frame's JPEG decoded once and kept as long as the frame lives.</summary>
    public static RgbImage Of(CameraFrame frame) => Decoded.GetValue(frame, f => FromJpeg(f.Jpeg));

    public static RgbImage Of(CameraImage image) => Of(image.Frame);

    public static RgbImage FromJpeg(byte[] jpeg)
    {
        using var stream = new MemoryStream(jpeg, writable: false);
        // Decoded once, straight into the bitmap that is read (no validation pass, no second copy).
        using var image = Image.FromStream(stream, useEmbeddedColorManagement: false, validateImageData: false);
        if (image is Bitmap bmp) return FromBitmap(bmp);
        using var copy = new Bitmap(image);
        return FromBitmap(copy);
    }

    public static RgbImage FromFile(string path) => FromJpeg(File.ReadAllBytes(path));

    public static RgbImage FromBitmap(Bitmap bmp)
    {
        int w = bmp.Width, h = bmp.Height;
        var data = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
        try
        {
            var rgb = new byte[w * h * 3];
            var row = new byte[data.Stride];
            for (int y = 0; y < h; y++)
            {
                Marshal.Copy(data.Scan0 + y * data.Stride, row, 0, data.Stride);
                for (int x = 0; x < w; x++)
                {
                    // GDI+ stores BGR
                    rgb[(y * w + x) * 3] = row[x * 3 + 2];
                    rgb[(y * w + x) * 3 + 1] = row[x * 3 + 1];
                    rgb[(y * w + x) * 3 + 2] = row[x * 3];
                }
            }
            return new RgbImage(w, h, rgb);
        }
        finally { bmp.UnlockBits(data); }
    }

    public Bitmap ToBitmap()
    {
        var bmp = new Bitmap(Width, Height, PixelFormat.Format24bppRgb);
        var data = bmp.LockBits(new Rectangle(0, 0, Width, Height), ImageLockMode.WriteOnly, PixelFormat.Format24bppRgb);
        try
        {
            var row = new byte[data.Stride];
            for (int y = 0; y < Height; y++)
            {
                for (int x = 0; x < Width; x++)
                {
                    row[x * 3 + 2] = Rgb[(y * Width + x) * 3];
                    row[x * 3 + 1] = Rgb[(y * Width + x) * 3 + 1];
                    row[x * 3] = Rgb[(y * Width + x) * 3 + 2];
                }
                Marshal.Copy(row, 0, data.Scan0 + y * data.Stride, data.Stride);
            }
        }
        finally { bmp.UnlockBits(data); }
        return bmp;
    }

    /// <summary>Bilinear resize (pixel centres aligned, as OpenCV INTER_LINEAR and PIL BILINEAR without antialiasing).</summary>
    public RgbImage Resize(int width, int height)
    {
        if (width == Width && height == Height) return this;
        var o = new byte[width * height * 3];
        double sx = Width / (double)width, sy = Height / (double)height;
        // Shrinking by more than 2: average first (box filter), so detail is not aliased.
        var src = this;
        if (sx > 2 || sy > 2)
        {
            int fx = Math.Max(1, (int)Math.Floor(sx / 1.5)), fy = Math.Max(1, (int)Math.Floor(sy / 1.5));
            if (fx > 1 || fy > 1) src = BoxShrink(fx, fy);
            sx = src.Width / (double)width; sy = src.Height / (double)height;
        }
        int sw = src.Width, sh = src.Height;
        var s = src.Rgb;
        Parallel.For(0, height, y =>
        {
            double fy = (y + 0.5) * sy - 0.5;
            int y0 = Math.Clamp((int)Math.Floor(fy), 0, sh - 1), y1 = Math.Min(y0 + 1, sh - 1);
            double wy = Math.Clamp(fy - y0, 0, 1);
            for (int x = 0; x < width; x++)
            {
                double fx = (x + 0.5) * sx - 0.5;
                int x0 = Math.Clamp((int)Math.Floor(fx), 0, sw - 1), x1 = Math.Min(x0 + 1, sw - 1);
                double wx = Math.Clamp(fx - x0, 0, 1);
                for (int c = 0; c < 3; c++)
                {
                    double v = (s[(y0 * sw + x0) * 3 + c] * (1 - wx) + s[(y0 * sw + x1) * 3 + c] * wx) * (1 - wy)
                             + (s[(y1 * sw + x0) * 3 + c] * (1 - wx) + s[(y1 * sw + x1) * 3 + c] * wx) * wy;
                    o[(y * width + x) * 3 + c] = (byte)Math.Clamp((int)Math.Round(v), 0, 255);
                }
            }
        });
        return new RgbImage(width, height, o);
    }

    RgbImage BoxShrink(int fx, int fy)
    {
        int w = Width / fx, h = Height / fy;
        var o = new byte[w * h * 3];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
                for (int c = 0; c < 3; c++)
                {
                    int sum = 0;
                    for (int j = 0; j < fy; j++)
                        for (int i = 0; i < fx; i++) sum += Rgb[((y * fy + j) * Width + x * fx + i) * 3 + c];
                    o[(y * w + x) * 3 + c] = (byte)(sum / (fx * fy));
                }
        return new RgbImage(w, h, o);
    }

    /// <summary>A part of the picture (clipped to it), as a new image; pixels outside are filled with <paramref name="fill"/>.</summary>
    public RgbImage Crop(int x0, int y0, int width, int height, byte fill = 0)
    {
        var o = new byte[width * height * 3];
        if (fill != 0) Array.Fill(o, fill);
        for (int y = 0; y < height; y++)
        {
            int sy = y0 + y;
            if (sy < 0 || sy >= Height) continue;
            for (int x = 0; x < width; x++)
            {
                int sx = x0 + x;
                if (sx < 0 || sx >= Width) continue;
                Array.Copy(Rgb, (sy * Width + sx) * 3, o, (y * width + x) * 3, 3);
            }
        }
        return new RgbImage(width, height, o);
    }

    /// <summary>Planar float tensor 1x3xHxW: (value / 255 - mean) / std per channel, RGB order (or BGR when asked).</summary>
    public float[] ToChw(float[] mean, float[] std, bool bgr = false, float scale = 1f / 255f)
    {
        int n = Width * Height;
        var t = new float[3 * n];
        var rgb = Rgb;
        // (v * scale - mean) / std = v * a + b, one channel plane per task
        Parallel.For(0, 3, c =>
        {
            int src = bgr ? 2 - c : c;
            float a = scale / std[c], b = -mean[c] / std[c];
            var plane = t.AsSpan(c * n, n);
            for (int i = 0; i < n; i++) plane[i] = rgb[i * 3 + src] * a + b;
        });
        return t;
    }

    /// <summary>Grey values 0 to 1 (ITU-R BT.601 weights), row-major.</summary>
    public float[] ToGrey()
    {
        int n = Width * Height;
        var g = new float[n];
        for (int i = 0; i < n; i++) g[i] = (0.299f * Rgb[i * 3] + 0.587f * Rgb[i * 3 + 1] + 0.114f * Rgb[i * 3 + 2]) / 255f;
        return g;
    }

    /// <summary>Resized to fit inside size x size keeping the aspect, padded at the right and bottom (as the Hugging Face
    /// processors of OWLv2 and SAM do). Returns the image and the scale from original to resized pixels.</summary>
    public (RgbImage Image, double Scale) FitPadded(int size, byte fill)
    {
        double s = size / (double)Math.Max(Width, Height);
        int w = Math.Max(1, (int)Math.Round(Width * s)), h = Math.Max(1, (int)Math.Round(Height * s));
        var r = Resize(w, h);
        return (PadFill(r, size, fill), s);
    }

    static RgbImage PadFill(RgbImage r, int size, byte fill)
    {
        var o = new byte[size * size * 3];
        Array.Fill(o, fill);
        for (int y = 0; y < r.Height; y++) Array.Copy(r.Rgb, y * r.Width * 3, o, y * size * 3, r.Width * 3);
        return new RgbImage(size, size, o);
    }
}
