using System.Globalization;

namespace DDU.UR10.Vision.Geometry;

/// <summary>
/// The camera's intrinsics, as ROS sensor_msgs/CameraInfo with the "plumb_bob" distortion model (OpenCV's five
/// coefficients k1, k2, p1, p2, k3). Pixels as in OpenCV: (0, 0) is the centre of the top-left pixel, x right, y down.
/// </summary>
public sealed record CameraInfo(int Width, int Height, double Fx, double Fy, double Cx, double Cy,
    double K1 = 0, double K2 = 0, double P1 = 0, double P2 = 0, double K3 = 0)
{
    /// <summary>Where the intrinsics came from: "calibrated", "device", "estimated" (a guess from the field of view).</summary>
    public string Source { get; init; } = "calibrated";

    /// <summary>Ginger's phone as calibrated on 2026-12-11 (solve_views.py), for a 540 x 960 portrait picture.</summary>
    public static CameraInfo GingerPhone => new(540, 960, 685.4307778746479, 685.4307778746479, 266.8507789394363,
        483.13515373793155, K1: -0.009297989259648014);

    /// <summary>A guess when nothing is known: 70 degrees across the long side (a typical phone main camera), no distortion.</summary>
    public static CameraInfo Guess(int width, int height)
    {
        double f = 0.5 * Math.Max(width, height) / Math.Tan(35 * Math.PI / 180);
        return new CameraInfo(width, height, f, f, (width - 1) / 2.0, (height - 1) / 2.0) { Source = "estimated" };
    }

    public bool HasDistortion => K1 != 0 || K2 != 0 || P1 != 0 || P2 != 0 || K3 != 0;

    /// <summary>The same camera at another picture size with the same aspect (a phone snapshot is larger than a live
    /// frame). Pixel centres scale about the corner (OpenCV convention), distortion is unitless and stays.</summary>
    public CameraInfo ScaledTo(int width, int height)
    {
        if (width == Width && height == Height) return this;
        double sx = width / (double)Width, sy = height / (double)Height;
        if (Math.Abs(sx - sy) > 0.02 * Math.Max(sx, sy))
            throw new ArgumentException(string.Create(CultureInfo.InvariantCulture,
                $"The picture is {width}x{height} but the camera was calibrated at {Width}x{Height}: a different aspect ratio."));
        return this with
        {
            Width = width,
            Height = height,
            Fx = Fx * sx,
            Fy = Fy * sy,
            Cx = (Cx + 0.5) * sx - 0.5,
            Cy = (Cy + 0.5) * sy - 0.5,
        };
    }

    /// <summary>Normalised image coordinates (x/z, y/z) to pixels, with distortion.</summary>
    public (double U, double V) Distort(double x, double y)
    {
        double r2 = x * x + y * y;
        double radial = 1 + r2 * (K1 + r2 * (K2 + r2 * K3));
        double xd = x * radial + 2 * P1 * x * y + P2 * (r2 + 2 * x * x);
        double yd = y * radial + P1 * (r2 + 2 * y * y) + 2 * P2 * x * y;
        return (Fx * xd + Cx, Fy * yd + Cy);
    }

    /// <summary>Pixels to normalised image coordinates (x/z, y/z), removing distortion by fixed-point iteration.</summary>
    public (double X, double Y) Undistort(double u, double v)
    {
        double xd = (u - Cx) / Fx, yd = (v - Cy) / Fy;
        if (!HasDistortion) return (xd, yd);
        double x = xd, y = yd;
        for (int i = 0; i < 20; i++)
        {
            double r2 = x * x + y * y;
            double radial = 1 + r2 * (K1 + r2 * (K2 + r2 * K3));
            double dx = 2 * P1 * x * y + P2 * (r2 + 2 * x * x);
            double dy = P1 * (r2 + 2 * y * y) + 2 * P2 * x * y;
            double nx = (xd - dx) / radial, ny = (yd - dy) / radial;
            if (Math.Abs(nx - x) < 1e-12 && Math.Abs(ny - y) < 1e-12) { x = nx; y = ny; break; }
            x = nx; y = ny;
        }
        return (x, y);
    }

    /// <summary>A point in the camera's optical frame (Z = line of sight) to pixels; null behind the camera.</summary>
    public (double U, double V)? Project(V3 p)
    {
        if (p.Z <= 1e-9) return null;
        return Distort(p.X / p.Z, p.Y / p.Z);
    }

    /// <summary>The direction (unit, optical frame) the pixel looks along.</summary>
    public V3 Ray(double u, double v)
    {
        var (x, y) = Undistort(u, v);
        return new V3(x, y, 1).Unit();
    }

    /// <summary>Horizontal field of view in degrees.</summary>
    public double HorizontalFovDegrees => 2 * Math.Atan(Width / (2 * Fx)) * 180 / Math.PI;

    public double VerticalFovDegrees => 2 * Math.Atan(Height / (2 * Fy)) * 180 / Math.PI;

    /// <summary>The ROS K matrix, row-major.</summary>
    public double[] K => [Fx, 0, Cx, 0, Fy, Cy, 0, 0, 1];

    /// <summary>The ROS D vector (plumb_bob).</summary>
    public double[] D => [K1, K2, P1, P2, K3];

    public override string ToString() => string.Create(CultureInfo.InvariantCulture,
        $"Camera Info {Width}x{Height}, f {Fx:0.#}/{Fy:0.#} px, centre ({Cx:0.#}, {Cy:0.#}), k1 {K1:0.####}, {Source}");

    /// <summary>Text form, one line, for storing in a Grasshopper file or a JSON file.</summary>
    public string ToText() => string.Join(" ", new double[] { Width, Height, Fx, Fy, Cx, Cy, K1, K2, P1, P2, K3 }
        .Select(d => d.ToString("R", CultureInfo.InvariantCulture))) + " " + Source;

    public static CameraInfo? FromText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var p = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (p.Length < 11) return null;
        var d = new double[11];
        for (int i = 0; i < 11; i++)
            if (!double.TryParse(p[i], NumberStyles.Float, CultureInfo.InvariantCulture, out d[i])) return null;
        return new CameraInfo((int)d[0], (int)d[1], d[2], d[3], d[4], d[5], d[6], d[7], d[8], d[9], d[10])
        {
            Source = p.Length > 11 ? p[11] : "calibrated",
        };
    }
}
