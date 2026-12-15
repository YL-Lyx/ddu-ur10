using DDU.UR10.Vision.Geometry;

namespace DDU.UR10.Vision;

/// <summary>
/// Depth for every pixel of a picture, as ROS sensor_msgs/Image with encoding 32FC1: metres along the line of sight
/// (the camera's Z, not the distance along the ray), 0 or NaN where unknown. It may be smaller than the colour picture;
/// it covers the same field of view, so pixel (u, v) of the colour picture is (u * Width / colour width, ...).
/// </summary>
public sealed class DepthImage
{
    public DepthImage(int width, int height, float[] metres, bool measured, string source)
    {
        if (metres.Length != width * height) throw new ArgumentException("The depth array does not match the size.");
        Width = width;
        Height = height;
        Metres = metres;
        Measured = measured;
        Source = source;
    }

    public int Width { get; }

    public int Height { get; }

    /// <summary>Row-major, Width x Height.</summary>
    public float[] Metres { get; }

    /// <summary>True for a depth camera, false for a model estimate (scale error, section 7 of COMPONENTS.md).</summary>
    public bool Measured { get; }

    /// <summary>Which device or model made it, and how its scale was set, for the status text.</summary>
    public string Source { get; }

    /// <summary>Depth at a colour-picture pixel (nearest depth pixel), or NaN.</summary>
    public double At(double u, double v, int colourWidth, int colourHeight)
    {
        int x = (int)Math.Round((u + 0.5) * Width / colourWidth - 0.5);
        int y = (int)Math.Round((v + 0.5) * Height / colourHeight - 0.5);
        if (x < 0 || y < 0 || x >= Width || y >= Height) return double.NaN;
        float d = Metres[y * Width + x];
        return d > 0 && float.IsFinite(d) ? d : double.NaN;
    }

    /// <summary>The 3D point (base frame, metres) of a colour pixel, or null.</summary>
    public V3? PointAt(CameraImage image, double u, double v)
    {
        if (image.Camera is not DDU.UR10.Core.Kinematics.Pose cam) return null;
        double z = At(u, v, image.Width, image.Height);
        if (double.IsNaN(z)) return null;
        var (x, y) = image.InfoOrGuess.Undistort(u, v);
        return cam.Apply(new V3(x * z, y * z, z));
    }

    /// <summary>A copy with every depth multiplied by <paramref name="scale"/>.</summary>
    public DepthImage Scaled(double scale, string source)
    {
        var m = new float[Metres.Length];
        for (int i = 0; i < m.Length; i++) m[i] = (float)(Metres[i] * scale);
        return new DepthImage(Width, Height, m, Measured, source);
    }
}
