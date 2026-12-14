using System.Buffers.Binary;

namespace DDU.UR10.Core.Gripper;

/// <summary>
/// SCHUNK EGH (IO-Link FW 3.x) process data as mapped by a TURCK FEN20-4IOL (direct mapping).
/// Port n (1..4): PDin = input registers 0x0001 + 0x10 (n-1), 4 words; PDout = holding registers 0x0801 + 0x10 (n-1),
/// 4 words. Process data byte 0 is the high byte of the first register.
/// Port of ur_cell/urcell/egh/protocol.py (docs/reference/teleop_spec.md, section 5.3).
/// </summary>
public static class EghProtocol
{
    // Command codes (PDout byte 0, bits 6..0). Code 0 is FastStop and triggers without an edge: never write it
    // except as an explicit fast stop.
    public const int CmdFastStop = 0;
    public const int CmdAcknowledge = 1;
    public const int CmdReference = 2;
    public const int CmdRelease = 3;
    public const int CmdGrip = 4;
    public const int CmdPosition = 5;
    public const int CmdRelative = 6;
    public const int CmdStroke = 7;
    public const int CmdStop = 8;
    public const int CmdCalibrate = 9;

    public const ushort ExecuteBit = 0x8000;

    // TURCK FEN20-4IOL registers
    public const ushort RegBasic = 0x0000;          // input register; bit 8 + n - 1 = DVS of port n
    public const ushort RegIdent = 0x1000;          // module identification (12 words)
    public const ushort RegMapVersion = 0x1017;     // register mapping revision (expected 2)
    public const ushort RegOutputWatchdog = 0x1120; // output watchdog, ms (0 = keep outputs). Never written.
    public const ushort RegConnectionMode = 0x1130; // bit 0 MB_OnlyOneWrite
    public const ushort RegConnectionTimeout = 0x1131; // seconds

    public static ushort PdinAddress(int port) => (ushort)(0x0001 + 0x10 * (port - 1));
    public static ushort PdoutAddress(int port) => (ushort)(0x0801 + 0x10 * (port - 1));

    /// <summary>Force in percent to the EGH force code (25 % deliberately not offered).</summary>
    public static int ForceCode(int percent) => percent switch
    {
        100 => 0,
        75 => 1,
        50 => 2,
        _ => throw new ArgumentOutOfRangeException(nameof(percent), "Force must be 50, 75 or 100 %."),
    };

    public static ushort ControlWord0(int command, bool execute = false, int workpiece = 0, int direction = 0) =>
        (ushort)((execute ? ExecuteBit : 0) | ((command & 0x7F) << 8) | ((workpiece & 0xF) << 4) | (direction & 1));

    /// <summary>The 4 PDout words for a command. Position in mm per jaw from the referenced zero.</summary>
    public static ushort[] Output(int command, bool execute, int forcePercent = 50, double positionMm = 0)
    {
        var (hi, lo) = FloatToRegisters((float)positionMm);
        return [ControlWord0(command, execute), (ushort)((ForceCode(forcePercent) & 7) << 8), hi, lo];
    }

    public static (ushort Hi, ushort Lo) FloatToRegisters(float value)
    {
        uint bits = BitConverter.SingleToUInt32Bits(value);
        return ((ushort)(bits >> 16), (ushort)(bits & 0xFFFF));
    }

    public static float RegistersToFloat(ushort hi, ushort lo) => BitConverter.UInt32BitsToSingle(((uint)hi << 16) | lo);
}

/// <summary>Decoded EGH status (PDin).</summary>
public readonly record struct EghStatus(
    bool DataValid,
    bool ProcessCommand,
    bool Blocked,
    bool EndStop,
    bool Success,
    bool Referenced,
    int Status,
    int Workpieces,
    int Sensors,
    double PositionMm)
{
    public static EghStatus Decode(ushort basic, ReadOnlySpan<ushort> words, int port = 1)
    {
        if (words.Length < 4) throw new ArgumentException("4 PDin words needed.", nameof(words));
        ushort w0 = words[0];
        return new EghStatus(
            DataValid: (basic & (1 << (8 + port - 1))) != 0,
            ProcessCommand: (w0 & (1 << 15)) != 0,
            Blocked: (w0 & (1 << 14)) != 0,
            EndStop: (w0 & (1 << 13)) != 0,
            Success: (w0 & (1 << 12)) != 0,
            Referenced: (w0 & (1 << 11)) != 0,
            Status: (w0 >> 8) & 0x7,
            Workpieces: w0 & 0xFF,
            Sensors: words[1],
            PositionMm: EghProtocol.RegistersToFloat(words[2], words[3]));
    }

    /// <summary>0 error, 1 out of spec, 2 maintenance, 3 ready.</summary>
    public string StatusName => Status switch
    {
        0 => "error",
        1 => "out of spec",
        2 => "maintenance",
        3 => "ready",
        _ => $"unknown ({Status})",
    };

    /// <summary>Distance between the finger inserts: open width (78 mm on Ginger) minus twice the jaw position.</summary>
    public double WidthMm(double openWidthMm = 78.0) => openWidthMm - 2 * PositionMm;
}
