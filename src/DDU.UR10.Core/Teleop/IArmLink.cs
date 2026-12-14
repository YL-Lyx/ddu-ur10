using DDU.UR10.Core.Rtde;
using DDU.UR10.Core.State;

namespace DDU.UR10.Core.Teleop;

/// <summary>
/// Called once per control cycle on the arm's own thread (sim timer, or the RTDE reader thread on the real robot,
/// once per received packet). Write the joint speeds into <paramref name="qd"/> (rad/s, 6 values) and return true
/// to send them; false sends zero speeds. Must return within a millisecond or two and never block.
/// </summary>
public delegate bool ArmCommandSource(RobotState state, Span<double> qd);

public enum ArmLinkState
{
    Stopped,
    Connecting,
    /// <summary>Reading the robot only; no program of ours runs.</summary>
    ReadOnly,
    /// <summary>Our program runs but holds the arm still until it is re-armed.</summary>
    Halted,
    /// <summary>Our program follows the commands.</summary>
    Running,
    Faulted,
}

/// <summary>The arm the teleop drives: <see cref="SimArm"/> or the real robot (UrArmLink). Thread-safe.</summary>
public interface IArmLink : IDisposable
{
    /// <summary>"simulated UR10", "UR10 192.168.1.101", ...</summary>
    string Description { get; }

    bool IsReal { get; }

    /// <summary>Recent joint states (shared with the camera).</summary>
    IJointHistory History { get; }

    /// <summary>The newest state, or null before the first one.</summary>
    RobotState? Latest { get; }

    ArmLinkState State { get; }

    /// <summary>One line for the status: what the link is doing or why it is not.</summary>
    string StatusText { get; }

    /// <summary>Why the robot may not move now ("" = it may): robot mode, safety mode, our program.</summary>
    string RobotProblem { get; }

    /// <summary>True when <see cref="RobotProblem"/> is only that our program is not running.</summary>
    bool ProblemIsProgram { get; }

    /// <summary>Set before <see cref="Start"/>; called on the arm's thread once per cycle.</summary>
    ArmCommandSource? CommandSource { get; set; }

    /// <summary>Starts reading (sim: the loop). Never moves the arm by itself.</summary>
    void Start();

    /// <summary>Sends our program (real) and leaves it halted. False with a reason (another program runs, robot not ready ...).</summary>
    bool TryStartProgram(bool replaceRunning, out string reason);

    /// <summary>Lets a halted program follow the commands again.</summary>
    void Rearm();

    /// <summary>Stops our program (real); the arm decelerates and stays still.</summary>
    void StopProgram();
}
