using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using DDU.UR10.Core.Gripper;
using DDU.UR10.Core.Time;

namespace DDU.UR10.Core.Tests;

/// <summary>One Modbus write the simulator received.</summary>
sealed record SimWrite(long T, int Connection, ushort Address, ushort[] Values)
{
    public int Command => (Values[0] >> 8) & 0x7F;
    public bool Execute => (Values[0] & EghProtocol.ExecuteBit) != 0;
    public bool IsStopOutputs => Values.Length == 4 && Values[0] == 0x0800 && Values[1] == 0 && Values[2] == 0 && Values[3] == 0;
}

/// <summary>
/// TURCK FEN20-4IOL + SCHUNK EGH on 127.0.0.1, IO-Link port 1. Port of ur_cell/urcell/egh/sim.py: power-up in ERROR
/// needing two acknowledges, referencing, execute-bit rising edge latches a command and the process-command echo
/// follows the execute bit, jaw motion at a constant speed (the first grip after referencing slower), grip stops on a
/// part of <see cref="PartWidthMm"/> or at the end stop, command code 0 = FastStop (ERROR). Test hooks: another writer
/// (<see cref="ExternalWrite"/>), dropped or refused connections, the TURCK output watchdog, and logs of every Modbus
/// write and every latched command.
/// </summary>
sealed class EghSimulator : IDisposable
{
    readonly object gate = new();
    readonly TcpListener listener;
    readonly Thread acceptThread;
    readonly Thread physicsThread;
    readonly List<TcpClient> clients = [];
    volatile bool stopped;
    int connections;

    readonly double speed;          // mm/s per jaw
    readonly double echoDelayS;
    readonly bool slowFirstGrip;
    readonly ushort[] holding = new ushort[4];
    readonly Dictionary<int, ushort> parameters = new()
    {
        [EghProtocol.RegMapVersion] = 2,
        [EghProtocol.RegOutputWatchdog] = 0,
        [EghProtocol.RegConnectionMode] = 0,
        [EghProtocol.RegConnectionTimeout] = 0,
    };
    readonly List<SimWrite> writes = [];
    readonly List<int> latched = [];
    int status;
    int acksNeeded;
    bool referenced, success, blocked, endStop, processCmd, prevExec, firstGripSlow;
    double position;
    (string Kind, double Target, double Speed)? motion;
    long? echoDue;
    long lastOutputT;
    double? partWidthMm;
    double? outputWatchdogS;
    bool dataValid = true;
    int fastStops;

    public EghSimulator(double openWidthMm = 78.0, double strokeMm = 40.0, double fullStrokeS = 0.8,
        double startPositionMm = 0.0, bool powerUpError = true, bool referencedAtStart = false,
        bool slowFirstGrip = true, double echoDelayS = 0.005)
    {
        OpenWidthMm = openWidthMm;
        StrokeMm = strokeMm;
        speed = strokeMm / fullStrokeS;
        this.echoDelayS = echoDelayS;
        this.slowFirstGrip = slowFirstGrip;
        position = startPositionMm;
        status = powerUpError ? 0 : 3;
        acksNeeded = powerUpError ? 2 : 0;
        referenced = referencedAtStart;
        lastOutputT = MonoClock.Now;

        listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        acceptThread = new Thread(Accept) { IsBackground = true, Name = "EGH sim accept" };
        acceptThread.Start();
        physicsThread = new Thread(Physics) { IsBackground = true, Name = "EGH sim physics" };
        physicsThread.Start();
    }

    public int Port => ((IPEndPoint)listener.LocalEndpoint).Port;
    public double OpenWidthMm { get; }
    public double StrokeMm { get; }

    /// <summary>Accepts connections and closes them at once (the client's first request fails).</summary>
    public volatile bool RefuseConnections;

    public int Connections => Volatile.Read(ref connections);

    public double? PartWidthMm { get { lock (gate) return partWidthMm; } set { lock (gate) partWidthMm = value; } }

    /// <summary>TURCK output watchdog: outputs not written for this long drop to 0 (= FastStop). Null: kept (Ginger).</summary>
    public double? OutputWatchdogS { get { lock (gate) return outputWatchdogS; } set { lock (gate) { outputWatchdogS = value; lastOutputT = MonoClock.Now; } } }

    public bool DataValid { get { lock (gate) return dataValid; } set { lock (gate) dataValid = value; } }
    public double WidthMm { get { lock (gate) return OpenWidthMm - 2 * position; } }
    public bool Moving { get { lock (gate) return motion is not null; } }
    public int Status { get { lock (gate) return status; } }
    public bool Referenced { get { lock (gate) return referenced; } }
    public int FastStops { get { lock (gate) return fastStops; } }
    public ushort[] Outputs { get { lock (gate) return [.. holding]; } }
    public SimWrite[] Writes { get { lock (gate) return [.. writes]; } }
    public int[] Latched { get { lock (gate) return [.. latched]; } }

    /// <summary>Another Modbus master writes PDout (not logged in <see cref="Writes"/>).</summary>
    public void ExternalWrite(params ushort[] values)
    {
        lock (gate)
        {
            values.CopyTo(holding, 0);
            lastOutputT = MonoClock.Now;
            OnOutput();
        }
    }

    /// <summary>Closes every open connection (a cable pull); the listener keeps accepting.</summary>
    public void DropClients()
    {
        lock (clients)
        {
            foreach (var c in clients) c.Dispose();
            clients.Clear();
        }
    }

    public void Dispose()
    {
        stopped = true;
        listener.Stop();
        DropClients();
        acceptThread.Join(TimeSpan.FromSeconds(1));
        physicsThread.Join(TimeSpan.FromSeconds(1));
    }

    // ------------------------------------------------------------------ device model (sim.py)

    void OnOutput()
    {
        int cmd = (holding[0] >> 8) & 0x7F;
        bool exe = (holding[0] & EghProtocol.ExecuteBit) != 0;
        if (cmd == EghProtocol.CmdFastStop)
        {
            fastStops++;
            motion = null;
            status = 0;
            acksNeeded = Math.Max(acksNeeded, 1);
            success = false;
        }
        else if (exe && !prevExec)
        {
            echoDue = MonoClock.Now + MonoClock.FromSeconds(echoDelayS);
            latched.Add(cmd);
            Start(cmd);
        }
        if (!exe)
        {
            echoDue = null;
            processCmd = false;
        }
        prevExec = exe;
    }

    void Start(int cmd)
    {
        double target = EghProtocol.RegistersToFloat(holding[2], holding[3]);
        success = false;
        if (cmd == EghProtocol.CmdAcknowledge)
        {
            if (status == 0 && --acksNeeded <= 0) status = 3;
            success = status != 0;
            return;
        }
        if (cmd == EghProtocol.CmdStop)
        {
            motion = null;
            success = true;
            return;
        }
        if (status == 0) return;   // ignored in error
        if (cmd == EghProtocol.CmdReference)
        {
            blocked = endStop = false;
            motion = ("reference", 0.0, speed);
            referenced = false;
        }
        else if (!referenced)
        {
            return;
        }
        else if (cmd == EghProtocol.CmdGrip)
        {
            blocked = endStop = false;
            double s = speed * (firstGripSlow ? 0.4 : 1.0);
            firstGripSlow = false;
            motion = ("grip", StrokeMm, s);
        }
        else if (cmd == EghProtocol.CmdRelease)
        {
            blocked = endStop = false;
            motion = ("release", 0.0, speed);
        }
        else if (cmd == EghProtocol.CmdPosition)
        {
            blocked = endStop = false;
            motion = ("position", Math.Clamp(target, 0.0, StrokeMm), speed * 1.5);
        }
    }

    void Tick(double dt)
    {
        lock (gate)
        {
            long now = MonoClock.Now;
            if (outputWatchdogS is double wd && holding.Any(w => w != 0) && MonoClock.SecondsBetween(lastOutputT, now) > wd)
            {
                Array.Clear(holding);
                OnOutput();
            }
            if (echoDue is long due && now >= due)
            {
                processCmd = true;
                echoDue = null;
            }
            if (motion is not { } m) return;
            var (kind, target, spd) = m;
            double step = spd * dt;
            if (kind is "grip" or "position" && partWidthMm is double part && target > position)
            {
                double contact = (OpenWidthMm - part) / 2;
                if (position + step >= contact && contact >= position - 1e-9)
                {
                    position = contact;
                    motion = null;
                    if (kind == "grip") (blocked, endStop, success) = (true, false, true);
                    else (blocked, success, status, acksNeeded) = (true, false, 0, 1);   // positioning into a part
                    return;
                }
            }
            if (Math.Abs(target - position) <= step)
            {
                position = target;
                motion = null;
                bool atEnd = position <= 1e-6 || position >= StrokeMm - 1e-6;
                switch (kind)
                {
                    case "reference":
                        (referenced, success, blocked, endStop) = (true, true, true, true);
                        firstGripSlow = slowFirstGrip;
                        break;
                    case "grip":
                        (blocked, endStop, success) = (true, true, false);
                        break;
                    case "release":
                        (blocked, endStop, success) = (true, true, true);
                        break;
                    default:
                        (success, blocked, endStop) = (true, false, atEnd);
                        break;
                }
            }
            else
            {
                position += target > position ? step : -step;
            }
        }
    }

    void Physics()
    {
        long last = MonoClock.Now;
        while (!stopped)
        {
            Thread.Sleep(2);
            long now = MonoClock.Now;
            Tick(MonoClock.SecondsBetween(last, now));
            last = now;
        }
    }

    // ------------------------------------------------------------------ registers

    ushort[] ReadInput(int address, int count)
    {
        lock (gate)
        {
            var (hi, lo) = EghProtocol.FloatToRegisters((float)position);
            ushort w0 = (ushort)((processCmd ? 1 << 15 : 0) | (blocked ? 1 << 14 : 0) | (endStop ? 1 << 13 : 0)
                | (success ? 1 << 12 : 0) | (referenced ? 1 << 11 : 0) | ((status & 7) << 8));
            ushort[] pd = [w0, 0, hi, lo];
            var result = new ushort[count];
            for (int i = 0; i < count; i++)
            {
                int a = address + i;
                result[i] = a == EghProtocol.RegBasic ? (ushort)(dataValid ? 1 << 8 : 0)
                    : a is >= 0x0001 and <= 0x0004 ? pd[a - 1]
                    : parameters.GetValueOrDefault(a);
            }
            return result;
        }
    }

    ushort[] ReadHolding(int address, int count)
    {
        lock (gate)
        {
            var result = new ushort[count];
            for (int i = 0; i < count; i++)
            {
                int a = address + i;
                result[i] = a is >= 0x0801 and <= 0x0804 ? holding[a - 0x0801] : parameters.GetValueOrDefault(a);
            }
            return result;
        }
    }

    void Write(int connection, int address, ushort[] values)
    {
        lock (gate)
        {
            writes.Add(new SimWrite(MonoClock.Now, connection, (ushort)address, values));
            if (address is < 0x0801 or > 0x0804)
            {
                for (int i = 0; i < values.Length; i++) parameters[address + i] = values[i];
                return;
            }
            for (int i = 0; i < values.Length && address - 0x0801 + i < 4; i++) holding[address - 0x0801 + i] = values[i];
            lastOutputT = MonoClock.Now;
            OnOutput();
        }
    }

    // ------------------------------------------------------------------ Modbus TCP server

    void Accept()
    {
        while (!stopped)
        {
            TcpClient c;
            try { c = listener.AcceptTcpClient(); }
            catch { return; }
            int id = Interlocked.Increment(ref connections);
            if (RefuseConnections)
            {
                c.Dispose();
                continue;
            }
            lock (clients) clients.Add(c);
            new Thread(() => Handle(c, id)) { IsBackground = true, Name = "EGH sim client" }.Start();
        }
    }

    void Handle(TcpClient c, int id)
    {
        try
        {
            var s = c.GetStream();
            var header = new byte[7];
            while (!stopped)
            {
                s.ReadExactly(header);
                int length = BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(4));
                var pdu = new byte[length - 1];
                s.ReadExactly(pdu);
                byte fn = pdu[0];
                int address = BinaryPrimitives.ReadUInt16BigEndian(pdu.AsSpan(1));
                int count = BinaryPrimitives.ReadUInt16BigEndian(pdu.AsSpan(3));
                byte[] reply;
                if (fn is 3 or 4)
                {
                    ushort[] regs = fn == 3 ? ReadHolding(address, count) : ReadInput(address, count);
                    reply = new byte[2 + 2 * count];
                    reply[0] = fn;
                    reply[1] = (byte)(2 * count);
                    for (int i = 0; i < count; i++) BinaryPrimitives.WriteUInt16BigEndian(reply.AsSpan(2 + 2 * i), regs[i]);
                }
                else if (fn == 6)
                {
                    Write(id, address, [(ushort)count]);
                    reply = pdu[..5];
                }
                else if (fn == 16)
                {
                    var values = new ushort[count];
                    for (int i = 0; i < count; i++) values[i] = BinaryPrimitives.ReadUInt16BigEndian(pdu.AsSpan(6 + 2 * i));
                    Write(id, address, values);
                    reply = pdu[..5];
                }
                else
                {
                    reply = [(byte)(fn | 0x80), 1];
                }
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
        finally
        {
            lock (clients) clients.Remove(c);
            c.Dispose();
        }
    }
}
