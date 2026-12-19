using System.Drawing;

namespace DDU.UR10.Vision.Imaging;

/// <summary>
/// JPEG and PNG bytes to pixels and back: GDI+ on Windows, Apple's Image I/O on macOS. Pixel values are taken as they are
/// in the file (no colour management), so both systems give the models the same picture.
/// </summary>
public static class ImageCodec
{
    public static RgbImage Decode(byte[] encoded) =>
        OperatingSystem.IsWindows() ? WindowsImages.Decode(encoded) : MacImages.Decode(encoded);

    /// <summary>JPEG bytes at the given quality (0 to 100).</summary>
    public static byte[] EncodeJpeg(RgbImage image, int quality)
    {
        if (!OperatingSystem.IsWindows()) return MacImages.Encode(image, MacImages.Jpeg, quality);
        using var bitmap = image.ToBitmap();
        return WindowsImages.EncodeJpeg(bitmap, quality);
    }

    public static byte[] EncodePng(RgbImage image)
    {
        if (!OperatingSystem.IsWindows()) return MacImages.Encode(image, MacImages.Png, 100);
        using var bitmap = image.ToBitmap();
        using var output = new MemoryStream();
        bitmap.Save(output, System.Drawing.Imaging.ImageFormat.Png);
        return output.ToArray();
    }

    /// <summary>The picture for drawing on the canvas. The stream must stay open while the image is used.</summary>
    public static Image Open(Stream stream) =>
        OperatingSystem.IsWindows() ? WindowsImages.Open(stream, validate: false) : Image.FromStream(stream);

    /// <summary>Re-encodes a JPEG at another size.</summary>
    internal static byte[] Resize(byte[] jpeg, int width, int height, int quality) =>
        OperatingSystem.IsWindows() ? WindowsImages.Resize(jpeg, width, height, quality) : MacImages.Resize(jpeg, width, height, quality);

    /// <summary>Two grey versions of a JPEG (0 to 255, row-major) and its size; throws when it is not a readable JPEG.</summary>
    internal static GreyPair Greys(byte[] jpeg, Func<int, int, (int Width, int Height)> firstSize, int secondWidth, int secondHeight) =>
        OperatingSystem.IsWindows()
            ? WindowsImages.Greys(jpeg, firstSize, secondWidth, secondHeight)
            : MacImages.Greys(jpeg, firstSize, secondWidth, secondHeight);

    internal readonly record struct GreyPair(int Width, int Height, float[] First, int FirstWidth, int FirstHeight, float[] Second);
}
