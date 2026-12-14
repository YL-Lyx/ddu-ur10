using System.Buffers.Binary;
using System.Text;

namespace DDU.UR10.Core.Rtde;

/// <summary>
/// RTDE wire format (Universal Robots, "Real-Time Data Exchange (RTDE) Guide"). All numbers are big-endian.
/// Packet: uint16 size (including the 3-byte header), uint8 type, payload.
/// </summary>
public static class RtdeProtocol
{
    public const int Port = 30004;

    public const byte RequestProtocolVersion = (byte)'V';   // 86
    public const byte GetUrControlVersion = (byte)'v';      // 118
    public const byte TextMessage = (byte)'M';              // 77
    public const byte DataPackage = (byte)'U';              // 85
    public const byte SetupOutputs = (byte)'O';             // 79
    public const byte SetupInputs = (byte)'I';              // 73
    public const byte Start = (byte)'S';                    // 83
    public const byte Pause = (byte)'P';                    // 80

    public const int HeaderSize = 3;

    /// <summary>Builds a complete packet.</summary>
    public static byte[] Packet(byte type, ReadOnlySpan<byte> payload)
    {
        int size = HeaderSize + payload.Length;
        if (size > ushort.MaxValue) throw new ArgumentException("RTDE packet too large.", nameof(payload));
        var packet = new byte[size];
        BinaryPrimitives.WriteUInt16BigEndian(packet, (ushort)size);
        packet[2] = type;
        payload.CopyTo(packet.AsSpan(HeaderSize));
        return packet;
    }

    public static byte[] ProtocolVersionPayload(ushort version)
    {
        var p = new byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(p, version);
        return p;
    }

    /// <summary>Output setup payload: v2 has a double frequency before the comma-separated names.</summary>
    public static byte[] SetupOutputsPayload(int protocolVersion, double frequency, IReadOnlyList<string> names)
    {
        byte[] text = Encoding.ASCII.GetBytes(string.Join(",", names));
        if (protocolVersion < 2) return text;
        var p = new byte[8 + text.Length];
        BinaryPrimitives.WriteDoubleBigEndian(p, frequency);
        text.CopyTo(p, 8);
        return p;
    }

    /// <summary>Size in bytes of one value of an RTDE type, or -1 if unknown.</summary>
    public static int SizeOf(string type) => type switch
    {
        "BOOL" or "UINT8" => 1,
        "UINT32" or "INT32" => 4,
        "UINT64" or "DOUBLE" => 8,
        "VECTOR3D" => 24,
        "VECTOR6D" => 48,
        "VECTOR6INT32" or "VECTOR6UINT32" => 24,
        _ => -1,
    };

    /// <summary>Decodes one value as doubles (vectors give several). Returns the number of bytes used.</summary>
    public static int Decode(string type, ReadOnlySpan<byte> data, Span<double> into)
    {
        switch (type)
        {
            case "BOOL":
            case "UINT8":
                into[0] = data[0];
                return 1;
            case "UINT32":
                into[0] = BinaryPrimitives.ReadUInt32BigEndian(data);
                return 4;
            case "INT32":
                into[0] = BinaryPrimitives.ReadInt32BigEndian(data);
                return 4;
            case "UINT64":
                into[0] = BinaryPrimitives.ReadUInt64BigEndian(data);
                return 8;
            case "DOUBLE":
                into[0] = BinaryPrimitives.ReadDoubleBigEndian(data);
                return 8;
            case "VECTOR3D":
                for (int i = 0; i < 3; i++) into[i] = BinaryPrimitives.ReadDoubleBigEndian(data[(8 * i)..]);
                return 24;
            case "VECTOR6D":
                for (int i = 0; i < 6; i++) into[i] = BinaryPrimitives.ReadDoubleBigEndian(data[(8 * i)..]);
                return 48;
            case "VECTOR6INT32":
                for (int i = 0; i < 6; i++) into[i] = BinaryPrimitives.ReadInt32BigEndian(data[(4 * i)..]);
                return 24;
            case "VECTOR6UINT32":
                for (int i = 0; i < 6; i++) into[i] = BinaryPrimitives.ReadUInt32BigEndian(data[(4 * i)..]);
                return 24;
            default:
                throw new InvalidDataException($"Unknown RTDE type {type}.");
        }
    }

    /// <summary>Number of doubles a type decodes to.</summary>
    public static int Width(string type) => type switch
    {
        "VECTOR3D" => 3,
        "VECTOR6D" or "VECTOR6INT32" or "VECTOR6UINT32" => 6,
        _ => 1,
    };

    /// <summary>Encodes one scalar input value. Integer types need an integral value in range.
    /// Returns the number of bytes written. Vector types are not used for inputs and are refused.</summary>
    public static int Encode(string type, double value, Span<byte> into)
    {
        switch (type)
        {
            case "DOUBLE":
                BinaryPrimitives.WriteDoubleBigEndian(into, value);
                return 8;
            case "INT32":
                BinaryPrimitives.WriteInt32BigEndian(into, (int)Integral(value, int.MinValue, int.MaxValue, type));
                return 4;
            case "UINT32":
                BinaryPrimitives.WriteUInt32BigEndian(into, (uint)Integral(value, 0, uint.MaxValue, type));
                return 4;
            case "UINT64":
                BinaryPrimitives.WriteUInt64BigEndian(into, (ulong)Integral(value, 0, 9007199254740992.0, type));
                return 8;
            case "BOOL":
            case "UINT8":
                into[0] = (byte)Integral(value, 0, 255, type);
                return 1;
            default:
                throw new NotSupportedException($"RTDE type {type} cannot be written as an input.");
        }
    }

    static double Integral(double value, double min, double max, string type)
    {
        if (value != Math.Floor(value) || value < min || value > max)
            throw new ArgumentOutOfRangeException(nameof(value), value, $"Not a valid {type} value.");
        return value;
    }
}
