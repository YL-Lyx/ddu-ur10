using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace DDU.UR10.Vision.Imaging;

#if MAC
/// <summary>Compiled on a Mac, against Rhino's System.Drawing, which lacks the calls below. Releases are compiled on Windows.</summary>
[SupportedOSPlatform("windows")]
static class WindowsImages
{
    public static Image Open(Stream stream, bool validate) => throw new PlatformNotSupportedException();
    public static RgbImage Decode(byte[] encoded) => throw new PlatformNotSupportedException();
    public static byte[] EncodeJpeg(Bitmap bitmap, long quality) => throw new PlatformNotSupportedException();
    public static byte[] Resize(byte[] jpeg, int width, int height, int quality) => throw new PlatformNotSupportedException();
    public static ImageCodec.GreyPair Greys(byte[] jpeg, Func<int, int, (int Width, int Height)> firstSize, int secondWidth, int secondHeight) =>
        throw new PlatformNotSupportedException();
}
#else
/// <summary>Pictures through GDI+. Uses calls that Rhino's System.Drawing for macOS does not have.</summary>
[SupportedOSPlatform("windows")]
static class WindowsImages
{
    public static Image Open(Stream stream, bool validate) =>
        Image.FromStream(stream, useEmbeddedColorManagement: false, validateImageData: validate);

    public static RgbImage Decode(byte[] encoded)
    {
        using var stream = new MemoryStream(encoded, writable: false);
        // Decoded once, straight into the bitmap that is read (no validation pass, no second copy).
        using var image = Open(stream, validate: false);
        if (image is Bitmap bmp) return FromBitmap(bmp);
        using var copy = new Bitmap(image);
        return FromBitmap(copy);
    }

    static RgbImage FromBitmap(Bitmap bmp)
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

    public static byte[] EncodeJpeg(Bitmap bitmap, long quality)
    {
        var codec = ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == ImageFormat.Jpeg.Guid);
        using var parameters = new EncoderParameters(1);
        parameters.Param[0] = new EncoderParameter(Encoder.Quality, quality);
        using var output = new MemoryStream();
        bitmap.Save(output, codec, parameters);
        return output.ToArray();
    }

    public static byte[] Resize(byte[] jpeg, int width, int height, int quality)
    {
        using var stream = new MemoryStream(jpeg, writable: false);
        using var image = Image.FromStream(stream);
        using var resized = new Bitmap(width, height, PixelFormat.Format24bppRgb);
        using (var g = Graphics.FromImage(resized))
        {
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.DrawImage(image, 0, 0, width, height);
        }
        return EncodeJpeg(resized, quality);
    }

    public static ImageCodec.GreyPair Greys(byte[] jpeg, Func<int, int, (int Width, int Height)> firstSize, int secondWidth, int secondHeight)
    {
        using var stream = new MemoryStream(jpeg, writable: false);
        using var image = Open(stream, validate: true);
        if (image.RawFormat.Guid != ImageFormat.Jpeg.Guid) throw new InvalidDataException("not a JPEG");
        var (w, h) = firstSize(image.Width, image.Height);
        return new ImageCodec.GreyPair(image.Width, image.Height, GreyResized(image, w, h), w, h, GreyResized(image, secondWidth, secondHeight));
    }

    static float[] GreyResized(Image image, int w, int h)
    {
        using var bitmap = new Bitmap(w, h, PixelFormat.Format24bppRgb);
        using (var g = Graphics.FromImage(bitmap))
        {
            g.InterpolationMode = InterpolationMode.HighQualityBilinear;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.DrawImage(image, new Rectangle(0, 0, w, h));
        }
        var data = bitmap.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
        try
        {
            var row = new byte[Math.Abs(data.Stride)];
            var grey = new float[w * h];
            for (int y = 0; y < h; y++)
            {
                Marshal.Copy(data.Scan0 + y * data.Stride, row, 0, row.Length);
                for (int x = 0; x < w; x++)
                {
                    int p = 3 * x;   // BGR
                    grey[y * w + x] = 0.114f * row[p] + 0.587f * row[p + 1] + 0.299f * row[p + 2];
                }
            }
            return grey;
        }
        finally
        {
            bitmap.UnlockBits(data);
        }
    }
}
#endif
