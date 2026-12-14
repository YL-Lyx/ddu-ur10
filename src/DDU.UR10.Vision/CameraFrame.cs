namespace DDU.UR10.Vision;

/// <summary>
/// One picture from the phone as the hub received it. Pose, joints and intrinsics are added by the
/// Grasshopper layer (they need the robot session); everything here comes from the phone alone.
/// </summary>
public sealed class CameraFrame
{
    /// <summary>Hub frame number, increasing.</summary>
    public required long Seq { get; init; }

    /// <summary>The phone's JPEG, not re-compressed.</summary>
    public required byte[] Jpeg { get; init; }

    public required int Width { get; init; }
    public required int Height { get; init; }

    /// <summary><see cref="DDU.UR10.Core.Time.MonoClock"/> ticks when the JPEG was fully received.</summary>
    public required long Arrived { get; init; }

    /// <summary>Transfer time the phone measured for its previous frames (X-Lag), milliseconds.</summary>
    public required double LagMs { get; init; }

    /// <summary>Estimated capture time: <see cref="Arrived"/> minus <see cref="LagMs"/>, in <see cref="DDU.UR10.Core.Time.MonoClock"/> ticks.</summary>
    public long Captured => Arrived - Clock.FromSeconds(LagMs / 1000.0);

    /// <summary>Variance of the Laplacian on a 240 px grey copy; higher = sharper.</summary>
    public required double Sharpness { get; init; }

    /// <summary>Snapshot request this frame answers (0 = ordinary live frame).</summary>
    public required int HiRequest { get; init; }

    /// <summary>True for a high-resolution frame taken on request.</summary>
    public bool IsHi => HiRequest > 0;

    /// <summary>Which paired phone sent it (its user agent, shortened).</summary>
    public required string Device { get; init; }

    internal float[] Small { get; init; } = Array.Empty<float>();

    /// <summary>Change against the frame about 0.2 s earlier, 0 to 1.</summary>
    internal double Step { get; set; }
}
