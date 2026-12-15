using DDU.UR10.Core.Kinematics;
using DDU.UR10.Core.State;
using DDU.UR10.Core.Time;
using DDU.UR10.Vision.Geometry;

namespace DDU.UR10.Vision;

/// <summary>
/// A camera frame plus the robot state when it was taken: the "Image" data type that Grasshopper passes on
/// (as ROS sensor_msgs/Image, with the capture time and the camera pose carried along because Grasshopper has no tf).
/// Poses are in the robot base frame (= Rhino world) in metres. The camera pose uses the optical convention:
/// Z = line of sight, X = image right, Y = image down (OpenCV, ROS REP 103 "_optical" frames).
/// </summary>
public sealed record CameraImage
{
    /// <summary>Half-width of the stillness window, seconds. The window is [Captured - 2w, Captured]: it lies in the
    /// past because the phone camera's own delay (not measured) only makes the real capture earlier.</summary>
    public const double StillWindowSeconds = 0.2;

    public required CameraFrame Frame { get; init; }

    /// <summary>Joint angles (radians) at the capture time, or null without a joint history covering it.</summary>
    public double[]? Joints { get; init; }

    /// <summary>Flange (tool0) pose at the capture time, or null.</summary>
    public Pose? Flange { get; init; }

    /// <summary>True when <see cref="Flange"/> is the controller's calibrated flange pose, false for nominal kinematics.</summary>
    public bool CalibratedFlange { get; init; }

    /// <summary>Camera pose at the capture time (flange pose times hand-eye), or null without a hand-eye or flange pose.</summary>
    public Pose? Camera { get; init; }

    /// <summary>True when no joint moved faster than 0.002 rad/s around the capture time; null when unknown
    /// (no joint history, or it does not cover the window yet).</summary>
    public bool? Still { get; init; }

    /// <summary>Intrinsics at this picture's size: from the camera device, from Calibrate Camera through the camera
    /// component's Camera Info input, or null when nothing is known.</summary>
    public CameraInfo? Info { get; init; }

    /// <summary>Depth aligned to the colour picture: measured by a depth camera or estimated by a model; null without.</summary>
    public DepthImage? Depth { get; init; }

    public int Width => Frame.Width;

    public int Height => Frame.Height;

    /// <summary>The intrinsics to use: <see cref="Info"/>, or a guess (70 degrees across the long side) marked estimated.</summary>
    public CameraInfo InfoOrGuess => Info ?? CameraInfo.Guess(Width, Height);

    /// <summary>The ray in the robot base frame (metres) through a pixel, or null without a camera pose.</summary>
    public Ray3? RayAt(double u, double v)
    {
        if (Camera is not Pose cam) return null;
        var d = InfoOrGuess.Ray(u, v);
        return new Ray3(cam.Origin(), cam.Rotate(d));
    }

    /// <summary>A base-frame point (metres) in pixels, or null without a camera pose or behind the camera.</summary>
    public (double U, double V)? Project(V3 world)
    {
        if (Camera is not Pose cam) return null;
        return InfoOrGuess.Project(cam.ApplyBack(world));
    }

    /// <summary>Looks the frame's capture time up in <paramref name="history"/>.</summary>
    /// <param name="handEye">Hand-eye calibration: camera pose in the flange frame, metres, optical axes; null if not known.</param>
    /// <param name="info">Intrinsics of the camera (any picture size with the same aspect); scaled to this frame.</param>
    public static CameraImage Locate(CameraFrame frame, IJointHistory? history, Pose? handEye, CameraInfo? info = null)
    {
        ArgumentNullException.ThrowIfNull(frame);
        CameraInfo? scaled = null;
        if (info is not null)
        {
            try { scaled = info.ScaledTo(frame.Width, frame.Height); }
            catch (ArgumentException) { scaled = null; }
        }
        if (history is null) return new CameraImage { Frame = frame, Info = scaled };

        long t = frame.Captured;
        double[]? joints = history.TryGetJoints(t, out var q) ? q : null;
        Pose? flange = null;
        bool calibrated = false;
        if (history.TryGetFlangePose(t, out var f, out bool cal))
        {
            flange = f;
            calibrated = cal;
        }

        bool? still = null;
        long w = MonoClock.FromSeconds(StillWindowSeconds);
        var (first, last) = history.Range;
        if (first != 0 && first <= t - 2 * w && last >= t)
            still = history.IsStill(t - w, StillWindowSeconds);

        return new CameraImage
        {
            Frame = frame,
            Joints = joints,
            Flange = flange,
            CalibratedFlange = calibrated,
            Camera = flange is Pose fl && handEye is Pose m ? fl * m : null,
            Still = still,
            Info = scaled,
        };
    }
}
