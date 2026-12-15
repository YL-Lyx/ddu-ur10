using System.Globalization;
using DDU.UR10.Core.Kinematics;
using DDU.UR10.Vision.Geometry;

namespace DDU.UR10.Vision.Calibration;

/// <summary>
/// What Calibrate Camera finds, as one object for the camera components: the intrinsics and, with a robot session, the
/// hand-eye (camera pose in the flange frame, optical axes) and where the board lay in the base. The held-out numbers
/// are from views left out of the fit.
/// </summary>
public sealed record CameraCalibration
{
    public required CameraInfo Info { get; init; }

    /// <summary>Camera pose in the flange (tool0) frame, metres: Z = line of sight, X = image right. Null when the
    /// pictures had no robot pose (intrinsics only).</summary>
    public Pose? HandEye { get; init; }

    /// <summary>The board in the base frame when it was calibrated (X, Y along the printed board, Z into the table).</summary>
    public Pose? Board { get; init; }

    /// <summary>Views used in the final fit.</summary>
    public int Views { get; init; }

    /// <summary>Median reprojection error of the corners in the final fit, pixels.</summary>
    public double MedianPx { get; init; } = double.NaN;

    /// <summary>Median errors on the held-out views: reprojection (pixels), camera position (metres), camera turn (radians).</summary>
    public double HeldOutPx { get; init; } = double.NaN;
    public double HeldOutM { get; init; } = double.NaN;
    public double HeldOutRad { get; init; } = double.NaN;

    public DateTime Created { get; init; } = DateTime.Now;

    public override string ToString()
    {
        var s = string.Create(CultureInfo.InvariantCulture, $"Calibration {Info.Width}x{Info.Height}, f {Info.Fx:0.#} px");
        if (HandEye is Pose h)
            s += string.Create(CultureInfo.InvariantCulture, $", camera ({h.X * 1000:0.0}, {h.Y * 1000:0.0}, {h.Z * 1000:0.0}) mm in the flange");
        else s += ", no hand-eye";
        if (double.IsFinite(HeldOutM))
            s += string.Create(CultureInfo.InvariantCulture, $"; held out {HeldOutPx:0.00} px, {HeldOutM * 1000:0.0} mm, {HeldOutRad * 180 / Math.PI:0.00} deg");
        else if (double.IsFinite(MedianPx))
            s += string.Create(CultureInfo.InvariantCulture, $"; {MedianPx:0.00} px");
        return s;
    }

    /// <summary>One line of text, for storing in a Grasshopper file.</summary>
    public string ToText()
    {
        static string P(Pose? p) => p is Pose q ? string.Join(",", Rigid.ToVector(q).Select(v => v.ToString("R", CultureInfo.InvariantCulture))) : "-";
        static string D(double v) => v.ToString("R", CultureInfo.InvariantCulture);
        return string.Join("|", "cal1", Info.ToText(), P(HandEye), P(Board), Views.ToString(CultureInfo.InvariantCulture),
            D(MedianPx), D(HeldOutPx), D(HeldOutM), D(HeldOutRad), Created.ToString("o", CultureInfo.InvariantCulture));
    }

    public static CameraCalibration? FromText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var p = text.Split('|');
        if (p.Length < 10 || p[0] != "cal1" || CameraInfo.FromText(p[1]) is not { } info) return null;
        static Pose? P(string s)
        {
            if (s == "-") return null;
            var v = s.Split(',').Select(x => double.Parse(x, CultureInfo.InvariantCulture)).ToArray();
            return v.Length == 6 ? Rigid.FromVector(v, 0) : null;
        }
        static double D(string s) => double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : double.NaN;
        try
        {
            return new CameraCalibration
            {
                Info = info, HandEye = P(p[2]), Board = P(p[3]), Views = int.Parse(p[4], CultureInfo.InvariantCulture),
                MedianPx = D(p[5]), HeldOutPx = D(p[6]), HeldOutM = D(p[7]), HeldOutRad = D(p[8]),
                Created = DateTime.TryParse(p[9], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var t) ? t : DateTime.MinValue,
            };
        }
        catch (FormatException) { return null; }
    }
}
