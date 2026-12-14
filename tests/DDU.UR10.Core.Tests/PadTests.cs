using DDU.UR10.Core.Pad;
using DDU.UR10.TestKit;

namespace DDU.UR10.Core.Tests;

public static class PadTests
{
    /// <summary>A neutral USB report: sticks centred, hat centred, no buttons, sensor time and battery set.</summary>
    static byte[] UsbReport(uint sensorTime = 1000)
    {
        var r = new byte[64];
        r[0] = 0x01;
        r[1] = r[2] = r[3] = r[4] = 128;
        r[8] = 0x08;   // hat centred
        BitConverter.GetBytes(sensorTime).CopyTo(r, 28);
        r[53] = 0x18;  // charging (1), battery 8 -> 80 %
        return r;
    }

    static byte[] BluetoothFull(byte[] usb)
    {
        var r = new byte[78];
        r[0] = 0x31;
        r[1] = 0x51;
        Array.Copy(usb, 1, r, 2, 63);
        BitConverter.GetBytes(DualSenseReport.Crc32(0xA1, r.AsSpan(0, 74))).CopyTo(r, 74);
        return r;
    }

    [Test]
    public static void NeutralUsbReport()
    {
        Assert.True(DualSenseReport.TryParse(UsbReport(), PadTransport.Usb, 5, out var s, out var e), $"parsed ({e})");
        Assert.Equal(PadReportKind.Usb, s!.Kind, "kind");
        Assert.True(s.SticksNeutral, "neutral");
        Assert.Equal(0u, s.Buttons, "no buttons");
        Assert.Equal(0, s.DpadX, "dpad x");
        Assert.Equal(0, s.DpadY, "dpad y");
        Assert.Equal(1000u, s.SensorTime, "sensor time");
        Assert.Equal(80, s.BatteryPercent, "battery");
        Assert.Equal(1, s.ChargingState, "charging");
    }

    [Test]
    public static void ButtonsUseTheRosBitOrder()
    {
        var r = UsbReport();
        r[8] = 0x08 | 0x20 | 0x80;   // Cross, Triangle
        r[9] = 0x01 | 0x20;          // L1, Options
        r[10] = 0x01 | 0x02;         // PS, touchpad
        Assert.True(DualSenseReport.TryParse(r, PadTransport.Usb, 0, out var s, out _), "parsed");
        Assert.True(s!.Pressed(PadButton.Cross) && s.Pressed(PadButton.Triangle), "face buttons");
        Assert.True(s.Pressed(PadButton.L1) && s.Pressed(PadButton.Options), "L1, Options");
        Assert.True(s.Pressed(PadButton.PS) && s.Pressed(PadButton.Touchpad), "PS, touchpad");
        Assert.False(s.Pressed(PadButton.Square) || s.Pressed(PadButton.Circle) || s.Pressed(PadButton.R1), "others");
        // ROS bits: Cross 1, Triangle 3, L1 4, Options 9, PS 12, Touchpad 13
        Assert.Equal((1u << 1) | (1u << 3) | (1u << 4) | (1u << 9) | (1u << 12) | (1u << 13), s.Buttons, "bit mask");
    }

    [Test]
    public static void HatToDpadMatchesRos()
    {
        // ROS: x = round(sin(hat * 45°)), y = round(cos(hat * 45°)); centred for 8 and above.
        for (int hat = 0; hat < 16; hat++)
        {
            var r = UsbReport();
            r[8] = (byte)hat;
            DualSenseReport.TryParse(r, PadTransport.Usb, 0, out var s, out _);
            int x = hat < 8 ? (int)Math.Round(Math.Sin(hat * Math.PI / 4), MidpointRounding.ToEven) : 0;
            int y = hat < 8 ? (int)Math.Round(Math.Cos(hat * Math.PI / 4), MidpointRounding.ToEven) : 0;
            Assert.Equal(x, s!.DpadX, $"x for hat {hat}");
            Assert.Equal(y, s.DpadY, $"y for hat {hat}");
        }
    }

    [Test]
    public static void StickConditioningMatchesRos()
    {
        // ROS: a = clamp((raw16 - 32767.5) / 32767.5), dead zone 0.12, rescale, signed square; winmm raw16 = byte * 257.
        foreach (byte b in new byte[] { 0, 10, 100, 120, 128, 140, 200, 255 })
        {
            double a = Math.Clamp((b * 257 - 32767.5) / 32767.5, -1, 1);
            a = Math.Abs(a) < 0.12 ? 0 : Math.Sign(a) * (Math.Abs(a) - 0.12) / 0.88;
            Assert.Near(a * Math.Abs(a), PadState.Stick(b), 1e-12, $"byte {b}");
        }
        var r = UsbReport();
        r[1] = 255; r[2] = 0;   // left stick full right and full up
        DualSenseReport.TryParse(r, PadTransport.Usb, 0, out var s, out _);
        Assert.Near(1, s!.LeftX, 1e-12, "right is +x");
        Assert.Near(1, s.LeftY, 1e-12, "up is +y");
    }

    [Test]
    public static void BluetoothFullMatchesUsbAndChecksCrc()
    {
        var usb = UsbReport(4242);
        usb[1] = 200; usb[8] = 0x08 | 0x40; usb[9] = 0x01;   // stick, Circle, L1
        var bt = BluetoothFull(usb);
        Assert.True(DualSenseReport.TryParse(bt, PadTransport.Bluetooth, 0, out var s, out var e), $"parsed ({e})");
        DualSenseReport.TryParse(usb, PadTransport.Usb, 0, out var u, out _);
        Assert.Equal(PadReportKind.BluetoothFull, s!.Kind, "kind");
        Assert.Equal(u!.Buttons, s.Buttons, "same buttons");
        Assert.Equal(u.RawLeftX, s.RawLeftX, "same stick");
        Assert.Equal(4242u, s.SensorTime, "sensor time");

        bt[10] ^= 0x01;   // flip one bit
        Assert.False(DualSenseReport.TryParse(bt, PadTransport.Bluetooth, 0, out _, out e), "corrupted report refused");
        Assert.Equal(PadReportError.BadCrc, e, "reason");
    }

    [Test]
    public static void BluetoothSimpleReport()
    {
        var r = new byte[78];   // Windows pads the 10-byte report
        r[0] = 0x01;
        r[1] = 128; r[2] = 0; r[3] = 128; r[4] = 128;
        r[5] = 0x08 | 0x20;     // hat centred, Cross
        r[6] = 0x01;            // L1
        r[7] = 0x01;            // PS
        Assert.True(DualSenseReport.TryParse(r, PadTransport.Bluetooth, 0, out var s, out var e), $"parsed ({e})");
        Assert.Equal(PadReportKind.BluetoothSimple, s!.Kind, "kind");
        Assert.True(s.Pressed(PadButton.Cross) && s.Pressed(PadButton.L1) && s.Pressed(PadButton.PS), "buttons");
        Assert.Near(1, s.LeftY, 1e-12, "left stick up");
        Assert.Equal(null, s.SensorTime, "no sensor time in simple mode");
        Assert.Equal(null, s.BatteryPercent, "no battery in simple mode");
    }

    [Test]
    public static void BadReportsAreRefused()
    {
        Assert.False(DualSenseReport.TryParse(new byte[64], PadTransport.Usb, 0, out _, out var e), "all zero");
        Assert.Equal(PadReportError.AllZero, e, "all-zero reason");
        var zeroAfterId = new byte[64];
        zeroAfterId[0] = 0x01;
        Assert.False(DualSenseReport.TryParse(zeroAfterId, PadTransport.Usb, 0, out _, out e), "zero after the ID");
        Assert.Equal(PadReportError.AllZero, e, "would decode as sticks up-left and d-pad up");
        Assert.False(DualSenseReport.TryParse(UsbReport().AsSpan(0, 9), PadTransport.Usb, 0, out _, out e), "short");
        Assert.Equal(PadReportError.Short, e, "short reason");
        var wrong = UsbReport();
        wrong[0] = 0x02;
        Assert.False(DualSenseReport.TryParse(wrong, PadTransport.Usb, 0, out _, out e), "wrong ID");
        Assert.Equal(PadReportError.WrongId, e, "wrong-ID reason");
        Assert.False(DualSenseReport.TryParse(UsbReport().AsSpan(0, 40), PadTransport.Usb, 0, out _, out e), "short USB");
    }

    [Test]
    public static void Crc32KnownValue()
    {
        // CRC-32/ISO-HDLC of "123456789" is 0xCBF43926; with the seed byte '1' first the remaining data is "23456789".
        Assert.Equal(0xCBF43926u, DualSenseReport.Crc32((byte)'1', "23456789"u8), "check value");
    }
}
