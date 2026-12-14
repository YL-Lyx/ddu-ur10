using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using DDU.UR10.Core.Gripper;
using DDU.UR10.Core.Modbus;
using DDU.UR10.Core.Time;
using DDU.UR10.TestKit;

namespace DDU.UR10.Core.Tests;

/// <summary>A Modbus TCP server on 127.0.0.1 with input and holding register tables; it records every write.</summary>
sealed class FakeModbusServer : IDisposable
{
    readonly TcpListener listener;
    readonly Thread thread;
    readonly CancellationTokenSource stop = new();
    public readonly Dictionary<ushort, ushort> Input = [];
    public readonly Dictionary<ushort, ushort> Holding = [];
    public readonly HashSet<ushort> Refused = [];   // addresses answered with exception 2 (illegal address)
    public int Writes;

    public FakeModbusServer()
    {
        listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        thread = new Thread(Serve) { IsBackground = true };
        thread.Start();
    }

    public int Port => ((IPEndPoint)listener.LocalEndpoint).Port;

    void Serve()
    {
        while (!stop.IsCancellationRequested)
        {
            TcpClient c;
            try { c = listener.AcceptTcpClient(); } catch { return; }
            new Thread(() => Handle(c)) { IsBackground = true }.Start();
        }
    }

    void Handle(TcpClient c)
    {
        using var _ = c;
        var s = c.GetStream();
        var header = new byte[7];
        try
        {
            while (true)
            {
                s.ReadExactly(header);
                int length = BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(4));
                var pdu = new byte[length - 1];
                s.ReadExactly(pdu);
                byte fn = pdu[0];
                ushort address = BinaryPrimitives.ReadUInt16BigEndian(pdu.AsSpan(1));
                ushort count = BinaryPrimitives.ReadUInt16BigEndian(pdu.AsSpan(3));
                byte[] reply;
                if (fn is 6 or 16) Interlocked.Increment(ref Writes);
                if (fn is 3 or 4)
                {
                    var table = fn == 3 ? Holding : Input;
                    bool refused;
                    lock (table) refused = Enumerable.Range(address, count).Any(a => Refused.Contains((ushort)a) || !table.ContainsKey((ushort)a));
                    if (refused) reply = [(byte)(fn | 0x80), 2];
                    else
                    {
                        reply = new byte[2 + 2 * count];
                        reply[0] = fn;
                        reply[1] = (byte)(2 * count);
                        lock (table)
                            for (int i = 0; i < count; i++)
                                BinaryPrimitives.WriteUInt16BigEndian(reply.AsSpan(2 + 2 * i), table[(ushort)(address + i)]);
                    }
                }
                else reply = [(byte)(fn | 0x80), 1];
                var frame = new byte[7 + reply.Length];
                header.AsSpan(0, 4).CopyTo(frame);
                BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(4), (ushort)(reply.Length + 1));
                frame[6] = header[6];
                reply.CopyTo(frame, 7);
                s.Write(frame);
            }
        }
        catch
        {
            // closed
        }
    }

    public void SetPdin(ushort w0, ushort w1, float positionMm, bool dataValid = true)
    {
        var (hi, lo) = EghProtocol.FloatToRegisters(positionMm);
        lock (Input)
        {
            Input[EghProtocol.RegBasic] = (ushort)(dataValid ? 1 << 8 : 0);
            Input[0x0001] = w0;
            Input[0x0002] = w1;
            Input[0x0003] = hi;
            Input[0x0004] = lo;
        }
    }

    public void Dispose()
    {
        stop.Cancel();
        listener.Stop();
        thread.Join(TimeSpan.FromSeconds(1));
    }
}

public static class GripperTests
{
    [Test]
    public static void FloatRegistersRoundTrip()
    {
        var (hi, lo) = EghProtocol.FloatToRegisters(12.5f);
        Assert.Equal((ushort)0x4148, hi, "high word of 12.5f");
        Assert.Equal((ushort)0x0000, lo, "low word of 12.5f");
        Assert.Near(12.5, EghProtocol.RegistersToFloat(hi, lo), 0, "back");
    }

    [Test]
    public static void ControlWordsMatchUrCell()
    {
        // Values computed with ur_cell/urcell/egh/protocol.py control_word0.
        Assert.Equal((ushort)0x0800, EghProtocol.ControlWord0(EghProtocol.CmdStop), "STOP");
        Assert.Equal((ushort)0x8400, EghProtocol.ControlWord0(EghProtocol.CmdGrip, execute: true), "GRIP execute");
        Assert.Equal((ushort)0x0531, EghProtocol.ControlWord0(EghProtocol.CmdPosition, workpiece: 3, direction: 1), "POSITION wp3 dir1");
        var output = EghProtocol.Output(EghProtocol.CmdPosition, execute: false, forcePercent: 50, positionMm: 12.5);
        Assert.Equal((ushort)0x0200, output[1], "force 50 % = code 2 in the high byte");
        Assert.Throws<ArgumentOutOfRangeException>(() => _ = EghProtocol.ForceCode(25), "25 % refused");
    }

    [Test]
    public static void StatusDecodes()
    {
        // ready (3), referenced, success, endstop; position 0 mm = fully open
        ushort w0 = (ushort)((1 << 13) | (1 << 12) | (1 << 11) | (3 << 8));
        var (hi, lo) = EghProtocol.FloatToRegisters(0f);
        var s = EghStatus.Decode(1 << 8, [w0, 0, hi, lo]);
        Assert.True(s.DataValid && s.EndStop && s.Success && s.Referenced, "flags");
        Assert.False(s.Blocked || s.ProcessCommand, "clear flags");
        Assert.Equal("ready", s.StatusName, "status");
        Assert.Near(78.0, s.WidthMm(), 1e-9, "open width");

        var gripped = EghStatus.Decode(0, [(ushort)((1 << 14) | (3 << 8)), 0, .. EghPair(20f)]);
        Assert.False(gripped.DataValid, "DVS bit 8 clear");
        Assert.True(gripped.Blocked, "blocked");
        Assert.Near(38.0, gripped.WidthMm(), 1e-6, "78 - 2 x 20");
    }

    static ushort[] EghPair(float v)
    {
        var (hi, lo) = EghProtocol.FloatToRegisters(v);
        return [hi, lo];
    }

    [Test]
    public static void ModbusClientReadsAndReportsExceptions()
    {
        using var server = new FakeModbusServer();
        server.Holding[0x1017] = 2;
        server.Refused.Add(0x1120);
        using var c = new ModbusTcpClient("127.0.0.1", server.Port);
        c.Connect();
        Assert.Equal((ushort)2, c.ReadHoldingRegisters(0x1017, 1)[0], "holding register");
        var e = Assert.Throws<ModbusException>(() => _ = c.ReadHoldingRegisters(0x1120, 1), "refused address");
        Assert.Equal((byte)2, e.Code, "illegal data address");
        Assert.True(c.Connected, "an exception reply keeps the connection");
        Assert.Equal((ushort)2, c.ReadHoldingRegisters(0x1017, 1)[0], "still works");
    }

    [Test]
    public static void MonitorReadsAndNeverWrites()
    {
        using var server = new FakeModbusServer();
        server.Holding[EghProtocol.RegMapVersion] = 2;
        server.Input[EghProtocol.RegOutputWatchdog] = 500;   // only as an input register: tests the fallback
        server.Holding[EghProtocol.RegConnectionMode] = 1;
        server.Holding[EghProtocol.RegConnectionTimeout] = 0;
        foreach (ushort a in new ushort[] { 0x0801, 0x0802, 0x0803, 0x0804 }) server.Holding[a] = 0;
        server.Holding[0x0801] = 0x0800;   // STOP, as a driver leaves it
        server.SetPdin((ushort)((1 << 13) | (1 << 12) | (1 << 11) | (3 << 8)), 0, 1.5f);

        using var monitor = new EghMonitor("127.0.0.1", server.Port, rateHz: 100);
        monitor.Start();
        var end = MonoClock.Now + MonoClock.FromSeconds(5);
        while (monitor.Reads < 10 && MonoClock.Now < end) Thread.Sleep(10);
        Assert.True(monitor.Reads >= 10, $"10 reads (status {monitor.Status}, error {monitor.LastError})");

        var r = monitor.Latest!;
        Assert.True(r.Status.DataValid && r.Status.Referenced, "flags");
        Assert.Near(75.0, r.Status.WidthMm(), 1e-6, "width");
        Assert.Equal(EghProtocol.CmdStop, r.OutputCommand, "current writer's command read back");
        Assert.False(r.OutputExecute, "execute bit");
        var d = monitor.Diagnostics!;
        Assert.Equal(2, d.MapVersion, "map version");
        Assert.Equal(500, d.OutputWatchdogMs, "watchdog via input register");
        Assert.Equal(true, d.OnlyOneWriter, "only one writer");
        Assert.Equal(0, server.Writes, "no Modbus writes at all");
    }
}
