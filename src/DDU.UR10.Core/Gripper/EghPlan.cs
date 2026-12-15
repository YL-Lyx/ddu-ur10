namespace DDU.UR10.Core.Gripper;

/// <summary>What one EGH step must leave behind. The same meaning in Simulation, in Teleop recordings and in the
/// generated hardware programs.</summary>
public enum EghState
{
    /// <summary>Fully open at the end stop (78 mm between the AUB inserts).</summary>
    Open,
    /// <summary>Closed on nothing: blocked at the closed end stop, no part between the inserts.</summary>
    ClosedEmpty,
    /// <summary>Holding a part of <see cref="EghStep.WidthMm"/>: blocked before the end stop with success.</summary>
    Holding,
}

/// <summary>A gripper state at one target. <see cref="WidthMm"/> is the gap the jaws end at (78, 0 or the part).</summary>
public readonly record struct EghStep(EghState State, double WidthMm, int ForcePercent)
{
    public override string ToString() => State switch
    {
        EghState.Open => "open",
        EghState.ClosedEmpty => "closed on nothing",
        _ => $"holding a {WidthMm:0.#} mm part",
    };
}

/// <summary>
/// Turns gaps (manual programming) and Teleop recordings into gripper states, and states into the actions a
/// program must run. Pure logic, no Rhino and no Robots, so it is unit-tested directly.
/// </summary>
public static class EghPlan
{
    public const double OpenWidthMm = 78.0;
    /// <summary>Typed gaps within this of 0 or 78 mean "closed on nothing" or "open".</summary>
    public const double InputSnapMm = 0.5;
    /// <summary>A measured gap of at least 78 - this counts as open.</summary>
    public const double OpenToleranceMm = 2.0;
    /// <summary>A measured gap of at most this counts as closed on nothing (a close on nothing reads -2 mm).</summary>
    public const double ClosedToleranceMm = 1.0;
    /// <summary>The hardware accepts a held part this far from the planned width (the PC driver's 5 mm, tighter).</summary>
    public const double PartToleranceMm = 3.0;
    /// <summary>Recorded widths of one held part may wander this much without a second grip.</summary>
    public const double HeldJitterMm = 1.0;
    public const int DefaultForcePercent = 50;

    public static bool IsValidForce(int percent) => percent is 50 or 75 or 100;

    /// <summary>A typed gap: 78 opens, 0 closes on nothing, anything between grips a part of that width.</summary>
    public static EghStep FromWidth(double widthMm, int forcePercent = DefaultForcePercent)
    {
        if (!double.IsFinite(widthMm) || widthMm < 0 || widthMm > OpenWidthMm)
            throw new ArgumentException($"EGH gap must be between 0 and {OpenWidthMm:0} mm, got {widthMm}.");
        if (!IsValidForce(forcePercent)) throw new ArgumentException("EGH grip force must be 50, 75 or 100 %.");
        if (widthMm >= OpenWidthMm - InputSnapMm) return new(EghState.Open, OpenWidthMm, forcePercent);
        if (widthMm <= InputSnapMm) return new(EghState.ClosedEmpty, 0, forcePercent);
        return new(EghState.Holding, widthMm, forcePercent);
    }

    /// <summary>
    /// A recorded pose. <paramref name="lastAction"/> is the last open/close the user started before recording
    /// (null in recordings made before it was stored). Measurements alone never create a grip: a mid-range gap
    /// is a part only when the driver confirmed the grip (<paramref name="held"/>).
    /// </summary>
    public static EghStep FromRecording(double measuredMm, bool held, GripperAction? lastAction, bool unsettled,
        int? forcePercent, out string? problem)
    {
        problem = null;
        int force = forcePercent is { } f && IsValidForce(f) ? f : DefaultForcePercent;
        if (unsettled || !double.IsFinite(measuredMm))
        {
            problem = "recorded while the jaws moved or the gripper was not ready";
            return new(EghState.Open, double.NaN, force);
        }
        if (held)
        {
            if (lastAction == GripperAction.Open)
                problem = "marked as holding, but the last command was open";
            return new(EghState.Holding, Math.Clamp(measuredMm, 0, OpenWidthMm), force);
        }
        if (measuredMm >= OpenWidthMm - OpenToleranceMm && lastAction != GripperAction.Close)
            return new(EghState.Open, OpenWidthMm, force);
        if (measuredMm <= ClosedToleranceMm && lastAction != GripperAction.Open)
            return new(EghState.ClosedEmpty, 0, force);
        problem = lastAction == null
            ? $"{measuredMm:0.0} mm is neither open nor closed, and this older recording does not say whether a part was held"
            : $"{measuredMm:0.0} mm after {(lastAction == GripperAction.Open ? "open" : "close")} without a confirmed grip";
        return new(EghState.Open, double.NaN, force);
    }

    /// <summary>The action to run on arrival at each target; null where the state does not change. Index 0 is the
    /// starting state and never an action. Throws for transitions the gripper cannot make.</summary>
    public static EghStep?[] Actions(IReadOnlyList<EghStep> states)
    {
        var actions = new EghStep?[states.Count];
        for (int i = 1; i < states.Count; i++)
        {
            EghStep from = states[i - 1], to = states[i];
            bool same = from.State == to.State &&
                (to.State != EghState.Holding || Math.Abs(from.WidthMm - to.WidthMm) <= HeldJitterMm);
            if (same) continue;
            if (from.State == EghState.Holding && to.State == EghState.Holding)
                throw new ArgumentException($"Target {i}: still holding a {from.WidthMm:0.#} mm part. Open before gripping a {to.WidthMm:0.#} mm part.");
            if (from.State != EghState.Open && to.State != EghState.Open)
                throw new ArgumentException($"Target {i}: {from} to {to} needs an open step in between.");
            actions[i] = to;
        }
        return actions;
    }
}
