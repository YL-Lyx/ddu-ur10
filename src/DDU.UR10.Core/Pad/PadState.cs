namespace DDU.UR10.Core.Pad;

/// <summary>Button bits in the order the ROS teleop used (winmm dwButtons), so ported logic keeps its numbers.</summary>
public enum PadButton
{
    Square = 0, Cross = 1, Circle = 2, Triangle = 3,
    L1 = 4, R1 = 5, L2 = 6, R2 = 7,
    Create = 8, Options = 9, L3 = 10, R3 = 11,
    PS = 12, Touchpad = 13, Mic = 14,
    EdgeFnLeft = 15, EdgeFnRight = 16, EdgeLeftPaddle = 17, EdgeRightPaddle = 18,
}

public enum PadReportKind { Usb, BluetoothSimple, BluetoothFull }

/// <summary>
/// One validated controller report. Raw stick bytes are 0..255 with the centre at 128; Y raw grows downwards.
/// The conditioned properties follow the ROS node (docs/reference/teleop_spec.md 1.5): dead zone 0.12, signed square,
/// Y up positive.
/// </summary>
public sealed record PadState(
    long T,
    PadReportKind Kind,
    byte RawLeftX, byte RawLeftY, byte RawRightX, byte RawRightY,
    byte RawL2, byte RawR2,
    int Hat,
    uint Buttons,
    byte Counter,
    uint? SensorTime,
    int? BatteryPercent,
    int? ChargingState)
{
    public const double DeadZone = 0.12;

    public double LeftX => Stick(RawLeftX);
    public double LeftY => 0.0 - Stick(RawLeftY);   // 0.0 - x avoids printing a negative zero
    public double RightX => Stick(RawRightX);
    public double RightY => 0.0 - Stick(RawRightY);
    public double L2 => RawL2 / 255.0;
    public double R2 => RawR2 / 255.0;

    /// <summary>D-pad x: hat 0 = up, clockwise in 45° steps; diagonals give both axes ±1; 8 and above = centred.</summary>
    public int DpadX => Hat switch { 1 or 2 or 3 => 1, 5 or 6 or 7 => -1, _ => 0 };
    public int DpadY => Hat switch { 7 or 0 or 1 => 1, 3 or 4 or 5 => -1, _ => 0 };

    public bool Pressed(PadButton b) => (Buttons & (1u << (int)b)) != 0;

    /// <summary>True when both sticks are inside the dead zone.</summary>
    public bool SticksNeutral => LeftX == 0 && LeftY == 0 && RightX == 0 && RightY == 0;

    /// <summary>
    /// Port of the ROS stick() (GT:142-148). winmm scaled the byte by 257, so (raw - 127.5) / 127.5 equals the ROS
    /// (value - 32767.5) / 32767.5 exactly.
    /// </summary>
    public static double Stick(byte raw)
    {
        double a = Math.Clamp((raw - 127.5) / 127.5, -1, 1);
        if (Math.Abs(a) < DeadZone) a = 0;
        else a = Math.Sign(a) * (Math.Abs(a) - DeadZone) / (1 - DeadZone);
        return a * Math.Abs(a);
    }

    public IEnumerable<PadButton> PressedButtons() =>
        Enum.GetValues<PadButton>().Where(Pressed);
}
