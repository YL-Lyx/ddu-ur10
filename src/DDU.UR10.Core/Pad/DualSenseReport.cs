namespace DDU.UR10.Core.Pad;

public enum PadReportError { None, Short, WrongId, AllZero, BadCrc }

/// <summary>
/// Parses and validates DualSense input reports (docs/reference/review_pad.md 1.2, 1.3):
/// USB 0x01 (64 bytes), Bluetooth simple 0x01 (10 bytes, Windows pads it to 78), Bluetooth full 0x31 (78 bytes, CRC32).
/// Byte 0 of the buffer is the report ID, as ReadFile returns it.
/// </summary>
public static class DualSenseReport
{
    public static bool TryParse(ReadOnlySpan<byte> r, PadTransport transport, long t, out PadState? state, out PadReportError error)
    {
        state = null;
        if (r.Length < 10) { error = PadReportError.Short; return false; }
        if (AllZeroAfterId(r)) { error = PadReportError.AllZero; return false; }

        if (transport == PadTransport.Usb)
        {
            if (r[0] != 0x01) { error = PadReportError.WrongId; return false; }
            if (r.Length < 64) { error = PadReportError.Short; return false; }
            state = Common(r[1..], t, PadReportKind.Usb);
        }
        else if (r[0] == 0x31)
        {
            if (r.Length < 78) { error = PadReportError.Short; return false; }
            uint expected = BitConverter.ToUInt32(r.Slice(74, 4));
            if (Crc32(0xA1, r[..74]) != expected) { error = PadReportError.BadCrc; return false; }
            state = Common(r[2..], t, PadReportKind.BluetoothFull);   // USB byte n = BT byte n + 1
        }
        else if (r[0] == 0x01)
        {
            // Simple mode: 1-4 sticks, 5 hat + face buttons, 6 like USB byte 9, 7 bit 0 PS bit 1 touchpad, 8 L2, 9 R2.
            uint buttons = (uint)(r[5] >> 4) | ((uint)r[6] << 4) | ((uint)(r[7] & 0x03) << 12);
            state = new PadState(t, PadReportKind.BluetoothSimple, r[1], r[2], r[3], r[4], r[8], r[9], r[5] & 0x0F,
                buttons, (byte)(r[7] >> 2), null, null, null);
        }
        else
        {
            error = PadReportError.WrongId;
            return false;
        }
        error = PadReportError.None;
        return true;
    }

    /// <summary>The common input struct (USB bytes 1..63, numbered here from 0).</summary>
    static PadState Common(ReadOnlySpan<byte> c, long t, PadReportKind kind)
    {
        uint buttons = (uint)(c[7] >> 4) | ((uint)c[8] << 4) | ((uint)(c[9] & 0x07) << 12) | ((uint)(c[9] >> 4) << 15);
        byte status = c[52];
        return new PadState(t, kind, c[0], c[1], c[2], c[3], c[4], c[5], c[7] & 0x0F, buttons, c[6],
            BitConverter.ToUInt32(c.Slice(27, 4)), Math.Min((status & 0x0F) * 10, 100), status >> 4);
    }

    static bool AllZeroAfterId(ReadOnlySpan<byte> r)
    {
        foreach (byte b in r[1..]) if (b != 0) return false;
        return true;
    }

    static readonly uint[] Table = MakeTable();

    static uint[] MakeTable()
    {
        var table = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            uint c = i;
            for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            table[i] = c;
        }
        return table;
    }

    /// <summary>CRC-32 (IEEE) over a seed byte followed by the data, as the DualSense uses over Bluetooth.</summary>
    public static uint Crc32(byte seed, ReadOnlySpan<byte> data)
    {
        uint crc = 0xFFFFFFFF;
        crc = Table[(crc ^ seed) & 0xFF] ^ (crc >> 8);
        foreach (byte b in data) crc = Table[(crc ^ b) & 0xFF] ^ (crc >> 8);
        return ~crc;
    }
}
