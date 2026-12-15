namespace DDU.UR10.Core.Gripper;

public enum GripperLevel { Ok, Warning, Error, Offline }

public enum GripperAction { Open, Close }

/// <summary>What the panel and the components show about a gripper. Immutable; read <see cref="IGripper.Snapshot"/> again for news.</summary>
public sealed record GripperSnapshot(
    bool Connected,     // real: Modbus connected, port data valid and nobody else writing; sim: always true
    double WidthMm,     // opening between the finger inserts; NaN when unknown
    bool Busy,          // a command is running
    bool Ready,         // open / close would be accepted now (referenced, no error, not busy)
    GripperLevel Level,
    string Message,     // e.g. "ready", "ready, not referenced", "another controller drives the gripper", "not connected"
    string LastResult)  // e.g. "open, 78.0 mm", "holding something 32.0 mm wide", "closed, nothing between the inserts"
{
    /// <summary>The last open or close the user started (the intent), null before the first.</summary>
    public GripperAction? LastAction { get; init; }

    /// <summary>The last close stopped on a part and the jaws still hold it (real EGH only).</summary>
    public bool Holding { get; init; }

    public static GripperSnapshot Offline(string message) =>
        new(false, double.NaN, false, false, GripperLevel.Offline, message, "");
}

/// <summary>
/// A gripper the teleop can open and close. Implemented by <see cref="SimGripper"/> (no hardware) and by the real
/// EGH-over-TURCK driver. All methods return at once and never throw; work runs on the gripper's own thread.
/// Thread-safe.
/// </summary>
public interface IGripper : IDisposable
{
    /// <summary>"simulated gripper", "SCHUNK EGH via TURCK 192.168.1.252", ...</summary>
    string Description { get; }

    /// <summary>Opening between the inserts when fully open (78 mm on Ginger's EGH with the AUB fingers).</summary>
    double OpenWidthMm { get; }

    GripperSnapshot Snapshot { get; }

    /// <summary>Grip force for the next close: 50, 75 or 100 %.</summary>
    int ForcePercent { get; set; }

    /// <summary>Starts opening or closing. False with a reason (busy, not referenced, not connected, ...) if not possible now.</summary>
    bool TryStart(GripperAction action, out string reason);

    /// <summary>Aborts a running command with a controlled stop (never FastStop). Safe to call at any time.</summary>
    void Stop();

    /// <summary>
    /// Acknowledges an alarm and runs the reference move (the jaws drive to the mechanical end stop).
    /// The caller has already asked the user whether the jaws are empty.
    /// </summary>
    bool TryEnable(out string reason);

    /// <summary>Acknowledges an alarm; for the real driver also takes the gripper back after another writer was detected.</summary>
    bool TryAcknowledge(out string reason);
}
