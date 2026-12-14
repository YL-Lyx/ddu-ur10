namespace DDU.UR10.Core.Gripper;

/// <summary>How an EGH command ended (outcome of ur_cell/urcell/egh/driver.py GripResult).</summary>
public enum EghOutcome
{
    /// <summary>Close: success and blocked, not at the end stop: holding a part.</summary>
    Gripped,
    /// <summary>Close: holding a part, but not of the expected width.</summary>
    GrippedWrongWidth,
    /// <summary>Close: blocked at the end stop without success: the jaws closed on nothing.</summary>
    NoPart,
    /// <summary>Open: success at the end stop.</summary>
    Released,
    /// <summary>Open: blocked before the end stop.</summary>
    Blocked,
    /// <summary>Move to a width: done.</summary>
    Positioned,
    /// <summary>Acknowledge, enable, stop: done.</summary>
    Ok,
    /// <summary>The command did not complete in time; a controlled STOP was sent.</summary>
    Timeout,
    /// <summary>Stopped on request; a controlled STOP was sent (grip force kept).</summary>
    Aborted,
    /// <summary>Refused, communication error, another controller, or the gripper went to ERROR.</summary>
    Error,
    /// <summary>The gripper ended with an unexpected flag combination.</summary>
    Unknown,
}

/// <summary>
/// Result of one EGH command. <see cref="WidthMm"/> is open width - 2 x jaw position as the driver computes it (not
/// clamped, so a close on nothing gives -2 mm on Ginger), NaN when unknown.
/// </summary>
public sealed record EghCommandResult(string Command, EghOutcome Outcome, double WidthMm, double DurationS, string Message)
{
    /// <summary>The ROS GripperCommand result's reached_goal.</summary>
    public bool ReachedGoal => Outcome is EghOutcome.Gripped or EghOutcome.Released or EghOutcome.Positioned or EghOutcome.Ok;

    /// <summary>The ROS GripperCommand result's stalled.</summary>
    public bool Stalled => Outcome is EghOutcome.Gripped or EghOutcome.GrippedWrongWidth or EghOutcome.NoPart or EghOutcome.Blocked;
}
