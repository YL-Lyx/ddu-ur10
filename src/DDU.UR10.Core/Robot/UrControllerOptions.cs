using DDU.UR10.Core.Rtde;

namespace DDU.UR10.Core.Robot;

/// <summary>
/// Settings of <see cref="UrController"/> and of the URScript program it sends. The defaults are the reviewed values
/// for DDU's UR10 CB3 arms (docs/DESIGN.md 5.2, docs/reference/review_ur.md 3.1-3.4); ports differ only in tests.
/// </summary>
public sealed record UrControllerOptions
{
    public int RtdePort { get; init; } = RtdeProtocol.Port;
    public int SecondaryPort { get; init; } = SecondaryClient.Port;
    public int DashboardPort { get; init; } = DashboardClient.Port;

    /// <summary>
    /// speedj acceleration a [rad/s^2] (of the leading joint). The PC already limits every joint to 5 rad/s^2 (the
    /// arm's MoveIt limit that the ROS version ran with), so 5 never shapes normal motion, keeps the PC's own stops
    /// as short as intended, and caps a faulty velocity step from the PC at the same 5 rad/s^2.
    /// </summary>
    public double Acceleration { get; init; } = 5.0;

    /// <summary>
    /// stopj deceleration [rad/s^2] when the program halts. UR's own External Control program uses stopj(4.0) when
    /// the PC stops talking. At teleop joint speeds (up to about 0.5 rad/s) the arm stops within 0.13 s and
    /// 0.03 rad, and the halt is never harsher than normal teleop motion.
    /// </summary>
    public double StopDeceleration { get; init; } = 4.0;

    /// <summary>
    /// Largest accepted joint-velocity vector norm [rad/s], checked on the PC before every write and again in the
    /// program (second layer). Teleop at 0.35 m/s TCP stays well below 1 rad/s; above the cap the PC writes zeros and
    /// holds, and the program halts on its own.
    /// </summary>
    public double MaxSpeedNorm { get; init; } = 1.5;

    /// <summary>Seconds without a new counter after which the program halts with stopj (the 0.1 s Servo stop).</summary>
    public double HaltAfter { get; init; } = 0.1;

    /// <summary>Seconds without a new counter after which the program exits.</summary>
    public double ExitAfter { get; init; } = 1.0;

    /// <summary>
    /// rtde_set_watchdog minimum frequency [Hz] on the counter register, action "stop" (second layer). 1 Hz fires
    /// together with the program's own 1 s exit, never during the 0.1 s halt, so a short stall leaves the program halted
    /// and re-armable.
    /// </summary>
    public double WatchdogMinHz { get; init; } = 1.0;

    /// <summary>How long <see cref="UrController.TryStartProgram"/> waits for our session and a heartbeat.</summary>
    public TimeSpan StartTimeout { get; init; } = TimeSpan.FromSeconds(3);

    /// <summary>How long <see cref="UrController.StopProgram"/> waits for the program to end.</summary>
    public TimeSpan StopTimeout { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Seconds without a new heartbeat after which the PC decides our program is gone (replaced, stopped on the
    /// pendant, crashed). Longer than the longest stopj at the speed cap (1.5 / 4 = 0.375 s), during which the
    /// program cannot write its heartbeat.
    /// </summary>
    public double HeartbeatTimeout { get; init; } = 1.0;

    /// <summary>First register the block search tries (24 = first register for RTDE clients).</summary>
    public int FirstRegister { get; init; } = RegisterSearch.First;

    /// <summary>Throws <see cref="ArgumentOutOfRangeException"/> for values outside the safe ranges.</summary>
    public void Validate()
    {
        static void Range(double v, double min, double max, string name)
        {
            if (!(v >= min && v <= max)) throw new ArgumentOutOfRangeException(name, v, $"{name} must be within {min}..{max}.");
        }
        Range(Acceleration, 0.5, 10, nameof(Acceleration));
        Range(StopDeceleration, 1, 10, nameof(StopDeceleration));
        Range(MaxSpeedNorm, 0.05, 3, nameof(MaxSpeedNorm));
        Range(HaltAfter, 0.02, 0.5, nameof(HaltAfter));
        Range(ExitAfter, HaltAfter + 0.1, 5, nameof(ExitAfter));
        Range(WatchdogMinHz, 0.2, 50, nameof(WatchdogMinHz));
        Range(StartTimeout.TotalSeconds, 0.5, 30, nameof(StartTimeout));
        Range(StopTimeout.TotalSeconds, 0.2, 30, nameof(StopTimeout));
        Range(HeartbeatTimeout, 0.2, 5, nameof(HeartbeatTimeout));
        Range(FirstRegister, RegisterSearch.First, RegisterSearch.Last, nameof(FirstRegister));
    }
}
