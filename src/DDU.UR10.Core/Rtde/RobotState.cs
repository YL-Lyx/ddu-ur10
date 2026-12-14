namespace DDU.UR10.Core.Rtde;

/// <summary>One state read from the controller. Times are MonoClock ticks; angles radians; lengths metres.</summary>
public sealed record RobotState(
    long T,
    long Arrival,
    double RobotTime,
    double[] Q,
    double[] Qd,
    double[] TcpPose,
    int RobotMode,
    int SafetyMode,
    int RuntimeState,
    double SpeedScaling,
    double TargetSpeedFraction)
{
    public string RobotModeName => RobotModes.RobotModeName(RobotMode);
    public string SafetyModeName => RobotModes.SafetyModeName(SafetyMode);
    public string RuntimeStateName => RobotModes.RuntimeStateName(RuntimeState);

    /// <summary>RUNNING and NORMAL: the arm may be moved (other checks still apply).</summary>
    public bool IsRunningNormal => RobotMode == RobotModes.Running && SafetyMode == RobotModes.Normal;
}

/// <summary>Controller mode codes (CB3 RTDE: robot_mode, safety_mode, runtime_state).</summary>
public static class RobotModes
{
    public const int Running = 7;
    public const int Normal = 1;

    public static string RobotModeName(int mode) => mode switch
    {
        -1 => "NO_CONTROLLER",
        0 => "DISCONNECTED",
        1 => "CONFIRM_SAFETY",
        2 => "BOOTING",
        3 => "POWER_OFF",
        4 => "POWER_ON",
        5 => "IDLE",
        6 => "BACKDRIVE",
        7 => "RUNNING",
        8 => "UPDATING_FIRMWARE",
        _ => $"MODE_{mode}",
    };

    public static string SafetyModeName(int mode) => mode switch
    {
        1 => "NORMAL",
        2 => "REDUCED",
        3 => "PROTECTIVE_STOP",
        4 => "RECOVERY",
        5 => "SAFEGUARD_STOP",
        6 => "SYSTEM_EMERGENCY_STOP",
        7 => "ROBOT_EMERGENCY_STOP",
        8 => "VIOLATION",
        9 => "FAULT",
        10 => "VALIDATE_JOINT_ID",
        11 => "UNDEFINED_SAFETY_MODE",
        _ => $"SAFETY_{mode}",
    };

    public static string RuntimeStateName(int state) => state switch
    {
        0 => "STOPPING",
        1 => "STOPPED",
        2 => "PLAYING",
        3 => "PAUSING",
        4 => "PAUSED",
        5 => "RESUMING",
        -1 => "UNKNOWN",
        _ => $"STATE_{state}",
    };
}
