using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using DDU.UR10.Core.Os;

namespace DDU.UR10.Vision.Imaging;

/// <summary>
/// Pictures through Apple's Image I/O and Core Graphics, which are part of macOS. Only plain C calls, so it also works
/// outside Rhino (tests). Pictures are drawn in their own colour space, so no pixel value is converted.
/// </summary>
[SupportedOSPlatform("macos")]
static class MacImages
{
    public const string Jpeg = "public.jpeg", Png = "public.png";

    const string Cg = "/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics";
    const string Io = "/System/Library/Frameworks/ImageIO.framework/ImageIO";
    const uint NoAlphaSkipLast = 5;
    const int RgbModel = 1, InterpolationHigh = 3, NumberDouble = 13;

    public static RgbImage Decode(byte[] encoded)
    {
        nint image = Load(encoded, null);
        try
        {
            int w = (int)CGImageGetWidth(image), h = (int)CGImageGetHeight(image);
            return new RgbImage(w, h, ToRgb(Draw(image, w, h)));
        }
        finally { CoreFoundation.Release(image); }
    }

    public static byte[] Encode(RgbImage image, string type, int quality)
    {
        int w = image.Width, h = image.Height;
        var pixels = new byte[w * h * 4];
        for (int i = 0, n = w * h; i < n; i++)
        {
            pixels[i * 4] = image.Rgb[i * 3];
            pixels[i * 4 + 1] = image.Rgb[i * 3 + 1];
            pixels[i * 4 + 2] = image.Rgb[i * 3 + 2];
            pixels[i * 4 + 3] = 255;
        }
        return Encode(pixels, w, h, type, quality);
    }

    public static byte[] Resize(byte[] jpeg, int width, int height, int quality)
    {
        nint image = Load(jpeg, null);
        try { return Encode(Draw(image, width, height), width, height, Jpeg, quality); }
        finally { CoreFoundation.Release(image); }
    }

    public static ImageCodec.GreyPair Greys(byte[] jpeg, Func<int, int, (int Width, int Height)> firstSize, int secondWidth, int secondHeight)
    {
        nint image = Load(jpeg, Jpeg);
        try
        {
            int w = (int)CGImageGetWidth(image), h = (int)CGImageGetHeight(image);
            var (fw, fh) = firstSize(w, h);
            var pixels = Draw(image, w, h);
            return new ImageCodec.GreyPair(w, h, GreyAreas(pixels, w, h, fw, fh), fw, fh, GreyAreas(pixels, w, h, secondWidth, secondHeight));
        }
        finally { CoreFoundation.Release(image); }
    }

    /// <summary>Grey picture at another size, each value the mean over the area it covers (OpenCV INTER_AREA, as phone_vision/hub.py).</summary>
    static float[] GreyAreas(byte[] rgbx, int w, int h, int outW, int outH)
    {
        // Rows first (every source row to outW), then columns.
        var columns = Cover(w, outW);
        var rows = Cover(h, outH);
        var narrow = new float[outW * h];
        Parallel.For(0, h, y =>
        {
            for (int x = 0; x < outW; x++)
            {
                var (first, weights) = columns[x];
                float sum = 0;
                for (int i = 0; i < weights.Length; i++)
                {
                    int p = (y * w + first + i) * 4;
                    sum += weights[i] * (0.299f * rgbx[p] + 0.587f * rgbx[p + 1] + 0.114f * rgbx[p + 2]);
                }
                narrow[y * outW + x] = sum;
            }
        });
        var result = new float[outW * outH];
        for (int y = 0; y < outH; y++)
        {
            var (first, weights) = rows[y];
            for (int i = 0; i < weights.Length; i++)
                for (int x = 0; x < outW; x++) result[y * outW + x] += weights[i] * narrow[(first + i) * outW + x];
        }
        return result;
    }

    /// <summary>For every output pixel the source pixels it covers and their shares (sum 1).</summary>
    static (int First, float[] Weights)[] Cover(int from, int to)
    {
        var cover = new (int, float[])[to];
        double scale = from / (double)to;
        for (int i = 0; i < to; i++)
        {
            double a = i * scale, b = (i + 1) * scale;
            int first = Math.Min((int)a, from - 1), last = Math.Clamp((int)Math.Ceiling(b) - 1, first, from - 1);
            var weights = new float[last - first + 1];
            for (int k = first; k <= last; k++) weights[k - first] = (float)((Math.Min(b, k + 1) - Math.Max(a, k)) / scale);
            float sum = weights.Sum();
            for (int k = 0; k < weights.Length; k++) weights[k] /= sum;
            cover[i] = (first, weights);
        }
        return cover;
    }

    // ------------------------------------------------------------------ Image I/O and Core Graphics

    /// <summary>The first picture in the bytes (a CGImage to release); <paramref name="onlyType"/> refuses other formats.</summary>
    static nint Load(byte[] encoded, string? onlyType)
    {
        nint data = CFDataCreate(0, encoded, encoded.Length), source = 0;
        try
        {
            if (data != 0) source = CGImageSourceCreateWithData(data, 0);
            if (source == 0) throw new InvalidDataException("not a picture");
            if (onlyType is not null && CoreFoundation.Text(CGImageSourceGetType(source)) != onlyType) throw new InvalidDataException("not a JPEG");
            nint image = CGImageSourceCreateImageAtIndex(source, 0, 0);
            if (image == 0 || CGImageSourceGetStatusAtIndex(source, 0) != 0)
            {
                if (image != 0) CoreFoundation.Release(image);
                throw new InvalidDataException("the picture is damaged");
            }
            return image;
        }
        finally
        {
            if (source != 0) CoreFoundation.Release(source);
            if (data != 0) CoreFoundation.Release(data);
        }
    }

    /// <summary>The picture drawn at w x h: 4 bytes per pixel (R, G, B, unused), top row first.</summary>
    static byte[] Draw(nint image, int w, int h)
    {
        var pixels = new byte[w * h * 4];
        nint own = CGImageGetColorSpace(image);   // not ours to release
        bool rgb = own != 0 && CGColorSpaceGetModel(own) == RgbModel && CGColorSpaceSupportsOutput(own);
        nint device = rgb ? 0 : CGColorSpaceCreateDeviceRGB();
        var pin = GCHandle.Alloc(pixels, GCHandleType.Pinned);
        nint context = 0;
        try
        {
            context = CGBitmapContextCreate(pin.AddrOfPinnedObject(), w, h, 8, w * 4, rgb ? own : device, NoAlphaSkipLast);
            if (context == 0) throw new InvalidDataException("this kind of picture is not supported");
            CGContextSetInterpolationQuality(context, InterpolationHigh);
            CGContextDrawImage(context, new Rect(0, 0, w, h), image);
            CGContextFlush(context);
            return pixels;
        }
        finally
        {
            if (context != 0) CoreFoundation.Release(context);
            pin.Free();
            if (device != 0) CoreFoundation.Release(device);
        }
    }

    static byte[] Encode(byte[] rgbx, int w, int h, string type, int quality)
    {
        var pin = GCHandle.Alloc(rgbx, GCHandleType.Pinned);
        nint space = CGColorSpaceCreateDeviceRGB(), context = 0, image = 0, output = 0, name = 0, destination = 0, key = 0, value = 0, options = 0;
        try
        {
            context = CGBitmapContextCreate(pin.AddrOfPinnedObject(), w, h, 8, w * 4, space, NoAlphaSkipLast);
            if (context == 0) throw new InvalidDataException("the picture could not be encoded");
            image = CGBitmapContextCreateImage(context);
            output = CFDataCreateMutable(0, 0);
            name = CoreFoundation.NewText(type);
            destination = CGImageDestinationCreateWithData(output, name, 1, 0);
            if (destination == 0) throw new InvalidDataException("the picture could not be encoded");
            double q = Math.Clamp(quality, 0, 100) / 100.0;
            key = CoreFoundation.NewText("kCGImageDestinationLossyCompressionQuality");
            value = CFNumberCreate(0, NumberDouble, ref q);
            options = CFDictionaryCreate(0, [key], [value], 1,
                CoreFoundation.Symbol("kCFTypeDictionaryKeyCallBacks"), CoreFoundation.Symbol("kCFTypeDictionaryValueCallBacks"));
            CGImageDestinationAddImage(destination, image, options);
            if (!CGImageDestinationFinalize(destination)) throw new InvalidDataException("the picture could not be encoded");
            var bytes = new byte[CFDataGetLength(output)];
            Marshal.Copy(CFDataGetBytePtr(output), bytes, 0, bytes.Length);
            return bytes;
        }
        finally
        {
            foreach (nint p in new[] { options, value, key, destination, name, output, image, context, space })
                if (p != 0) CoreFoundation.Release(p);
            pin.Free();
        }
    }

    static byte[] ToRgb(byte[] rgbx)
    {
        var rgb = new byte[rgbx.Length / 4 * 3];
        for (int i = 0, n = rgbx.Length / 4; i < n; i++)
        {
            rgb[i * 3] = rgbx[i * 4];
            rgb[i * 3 + 1] = rgbx[i * 4 + 1];
            rgb[i * 3 + 2] = rgbx[i * 4 + 2];
        }
        return rgb;
    }

    [StructLayout(LayoutKind.Sequential)]
    readonly struct Rect(double x, double y, double w, double h)
    {
        public readonly double X = x, Y = y, Width = w, Height = h;
    }

    [DllImport(CoreFoundation.Library)] static extern nint CFDataCreate(nint allocator, byte[] bytes, nint length);
    [DllImport(CoreFoundation.Library)] static extern nint CFDataCreateMutable(nint allocator, nint capacity);
    [DllImport(CoreFoundation.Library)] static extern nint CFDataGetLength(nint data);
    [DllImport(CoreFoundation.Library)] static extern nint CFDataGetBytePtr(nint data);
    [DllImport(CoreFoundation.Library)] static extern nint CFNumberCreate(nint allocator, nint type, ref double value);
    [DllImport(CoreFoundation.Library)] static extern nint CFDictionaryCreate(nint allocator, nint[] keys, nint[] values, nint count, nint keyCallbacks, nint valueCallbacks);

    [DllImport(Io)] static extern nint CGImageSourceCreateWithData(nint data, nint options);
    [DllImport(Io)] static extern nint CGImageSourceGetType(nint source);
    [DllImport(Io)] static extern int CGImageSourceGetStatusAtIndex(nint source, nint index);
    [DllImport(Io)] static extern nint CGImageSourceCreateImageAtIndex(nint source, nint index, nint options);
    [DllImport(Io)] static extern nint CGImageDestinationCreateWithData(nint data, nint type, nint count, nint options);
    [DllImport(Io)] static extern void CGImageDestinationAddImage(nint destination, nint image, nint options);
    [DllImport(Io)] [return: MarshalAs(UnmanagedType.U1)] static extern bool CGImageDestinationFinalize(nint destination);

    [DllImport(Cg)] static extern nint CGImageGetWidth(nint image);
    [DllImport(Cg)] static extern nint CGImageGetHeight(nint image);
    [DllImport(Cg)] static extern nint CGImageGetColorSpace(nint image);
    [DllImport(Cg)] static extern int CGColorSpaceGetModel(nint space);
    [DllImport(Cg)] [return: MarshalAs(UnmanagedType.U1)] static extern bool CGColorSpaceSupportsOutput(nint space);
    [DllImport(Cg)] static extern nint CGColorSpaceCreateDeviceRGB();
    [DllImport(Cg)] static extern nint CGBitmapContextCreate(nint data, nint width, nint height, nint bitsPerComponent, nint bytesPerRow, nint space, uint info);
    [DllImport(Cg)] static extern nint CGBitmapContextCreateImage(nint context);
    [DllImport(Cg)] static extern void CGContextSetInterpolationQuality(nint context, int quality);
    [DllImport(Cg)] static extern void CGContextDrawImage(nint context, Rect rect, nint image);
    [DllImport(Cg)] static extern void CGContextFlush(nint context);
}
