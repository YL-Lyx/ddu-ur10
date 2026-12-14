using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using DDU.UR10.Core.Robot;
using DDU.UR10.Core.Rtde;
using DDU.UR10.Core.Time;

namespace DDU.UR10.Core.Tests;

/// <summary>
/// A fake UR controller on 127.0.0.1 for <see cref="UrController"/> tests: RTDE (outputs, inputs with per-client
/// claims and IN_USE answers, input packages applied to a register table), an emulated teleop program parsed from the
/// script that arrives on the fake secondary port (same rules as the URScript: counter, halt, re-arm, exit, heartbeat),
/// and a fake dashboard. <see cref="FakeRtdeServer"/> stays the fake for the read-only reader tests; this one adds the
/// write side, so it has its own RTDE server.
/// </summary>
sealed class FakeUrController : IDisposable
{
    public sealed record InputPackage(int Connection, string[] Names, double[] Values);

    readonly object sync = new();
    readonly CancellationTokenSource stop = new();
    readonly TcpListener rtde, secondary;
    readonly TcpListener? dashboard;
    readonly List<Thread> threads = [];
    readonly List<Conn> conns = [];
    readonly Dictionary<string, Conn> claims = [];
    readonly double[] inDoubles = new double[48];
    readonly int[] inInts = new int[48];
    readonly int[] outInts = new int[48];
    readonly double[] q = [0, -1.57, 1.57, -1.57, -1.57, 0];
    readonly long t0 = MonoClock.Now;
    long lastCycle;
    int nextConn;

    public FakeUrController(bool dashboardEnabled = true, int maxProtocol = 2)
    {
        MaxProtocol = maxProtocol;
        rtde = Listen();
        secondary = Listen();
        if (dashboardEnabled)
        {
            dashboard = Listen();
            DashboardPort = ((IPEndPoint)dashboard.LocalEndpoint).Port;
        }
        else
        {
            var probe = Listen();   // a port where nothing listens: connections are refused
            DashboardPort = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
        }
        Spawn("rtde accept", () => AcceptLoop(rtde, ServeRtde));
        Spawn("secondary accept", () => AcceptLoop(secondary, ServeSecondary));
        if (dashboard is not null) Spawn("dashboard accept", () => AcceptLoop(dashboard, ServeDashboard));
        Spawn("cycle", CycleLoop);
    }

    // ---- configuration
    public int MaxProtocol { get; }
    public volatile int RobotMode = RobotModes.Running;
    public volatile int SafetyMode = RobotModes.Normal;
    public volatile bool OtherProgramRunning;
    public double SpeedFraction = 1.0;
    public uint Major = 3, Minor = 15, Bugfix = 8;
    public string Model = "UR10";
    /// <summary>Input variables another client holds (answered IN_USE).</summary>
    public readonly HashSet<string> ForeignClaims = [];
    /// <summary>False: scripts arrive but never run (like a compile error).</summary>
    public volatile bool RunScripts = true;
    /// <summary>True: input packages arrive but are not applied (a stalled link as the program sees it).</summary>
    public volatile bool FreezeInputs;

    // ---- records
    public readonly List<string> Scripts = [];
    public readonly List<string> DashboardCommands = [];
    public readonly List<InputPackage> Packages = [];
    public int InputSetups, StartsWithInputs;
    public string? ExitReason;
    FakeProgram? program;

    public int RtdePort => ((IPEndPoint)rtde.LocalEndpoint).Port;
    public int SecondaryPort => ((IPEndPoint)secondary.LocalEndpoint).Port;
    public int DashboardPort { get; }

    public UrControllerOptions Options(UrControllerOptions? b = null) =>
        (b ?? new UrControllerOptions()) with { RtdePort = RtdePort, SecondaryPort = SecondaryPort, DashboardPort = DashboardPort };

    public bool ProgramAlive { get { lock (sync) return program is { Alive: true }; } }
    public bool ProgramRunning { get { lock (sync) return program is { Alive: true, Running: true }; } }
    public UrHaltReason ProgramReason { get { lock (sync) return program?.Reason ?? UrHaltReason.None; } }
    public double InDouble(int i) { lock (sync) return inDoubles[i]; }
    public int InInt(int i) { lock (sync) return inInts[i]; }
    public int OutInt(int i) { lock (sync) return outInts[i]; }
    public int ClaimCount { get { lock (sync) return claims.Count; } }
    public int ScriptCount { get { lock (sync) return Scripts.Count; } }

    public void WriteOutputInt(int i, int value) { lock (sync) outInts[i] = value; }

    /// <summary>Another program replaces ours: ours stops without zeroing anything; the new one runs.</summary>
    public void ReplaceProgram()
    {
        lock (sync)
        {
            if (program is not null) program.Alive = false;
            program = null;
            OtherProgramRunning = true;
        }
    }

    /// <summary>Input packages from one connection, in arrival order.</summary>
    public List<InputPackage> PackagesFrom(int connection)
    {
        lock (sync) return Packages.Where(p => p.Connection == connection).ToList();
    }

    /// <summary>The connection that sent the most recent input package (the control link).</summary>
    public int LastInputConnection { get { lock (sync) return Packages.Count == 0 ? -1 : Packages[^1].Connection; } }

    // ------------------------------------------------------------------------------------------------ plumbing

    static TcpListener Listen()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        return l;
    }

    void Spawn(string name, Action body)
    {
        var t = new Thread(() => { try { body(); } catch { /* shutting down */ } }) { IsBackground = true, Name = "FakeUr " + name };
        lock (threads) threads.Add(t);
        t.Start();
    }

    void AcceptLoop(TcpListener listener, Action<TcpClient> serve)
    {
        while (!stop.IsCancellationRequested)
        {
            TcpClient c;
            try { c = listener.AcceptTcpClient(); }
            catch { return; }
            c.NoDelay = true;
            Spawn("client", () => { using (c) serve(c); });
        }
    }

    // ------------------------------------------------------------------------------------------------ RTDE

    sealed class Conn(int id, TcpClient client)
    {
        public readonly int Id = id;
        public readonly TcpClient Client = client;
        public readonly NetworkStream Stream = client.GetStream();
        public readonly object WriteLock = new();
        public int Protocol = 1;
        public string[]? OutNames;
        public string[]? OutTypes;
        public volatile bool Streaming;
        public readonly Dictionary<int, (string[] Names, string[] Types)> Inputs = [];

        public void Send(byte type, byte[] payload)
        {
            var p = RtdeProtocol.Packet(type, payload);
            lock (WriteLock) Stream.Write(p, 0, p.Length);
        }
    }

    string? OutputType(string name)
    {
        switch (name)
        {
            case "timestamp" or "speed_scaling" or "target_speed_fraction": return "DOUBLE";
            case "actual_q" or "actual_qd" or "actual_TCP_pose": return "VECTOR6D";
            case "robot_mode" or "safety_mode": return "INT32";
            case "runtime_state": return "UINT32";
        }
        var m = Regex.Match(name, @"^output_(int|double)_register_(\d+)$");
        if (!m.Success || !RegisterExists(int.Parse(m.Groups[2].Value))) return null;
        return m.Groups[1].Value == "int" ? "INT32" : "DOUBLE";
    }

    string? InputType(string name)
    {
        var m = Regex.Match(name, @"^input_(int|double)_register_(\d+)$");
        if (!m.Success || !RegisterExists(int.Parse(m.Groups[2].Value))) return null;
        return m.Groups[1].Value == "int" ? "INT32" : "DOUBLE";
    }

    bool RegisterExists(int n) => n >= 0 && (n < 24 || (n <= 47 && (Major > 3 || Minor >= 9)));

    void ServeRtde(TcpClient client)
    {
        Conn c;
        lock (sync)
        {
            c = new Conn(++nextConn, client);
            conns.Add(c);
        }
        try
        {
            var header = new byte[3];
            while (!stop.IsCancellationRequested)
            {
                c.Stream.ReadExactly(header);
                var payload = new byte[BinaryPrimitives.ReadUInt16BigEndian(header) - 3];
                c.Stream.ReadExactly(payload);
                Handle(c, header[2], payload);
            }
        }
        catch
        {
            // client went away
        }
        finally
        {
            lock (sync)
            {
                conns.Remove(c);
                foreach (var k in claims.Where(kv => kv.Value == c).Select(kv => kv.Key).ToList()) claims.Remove(k);
            }
        }
    }

    void Handle(Conn c, byte type, byte[] payload)
    {
        switch (type)
        {
            case RtdeProtocol.RequestProtocolVersion:
            {
                int requested = BinaryPrimitives.ReadUInt16BigEndian(payload);
                bool ok = requested <= MaxProtocol;
                if (ok) c.Protocol = requested;
                c.Send(type, [(byte)(ok ? 1 : 0)]);
                break;
            }
            case RtdeProtocol.GetUrControlVersion:
            {
                var v = new byte[16];
                BinaryPrimitives.WriteUInt32BigEndian(v, Major);
                BinaryPrimitives.WriteUInt32BigEndian(v.AsSpan(4), Minor);
                BinaryPrimitives.WriteUInt32BigEndian(v.AsSpan(8), Bugfix);
                BinaryPrimitives.WriteUInt32BigEndian(v.AsSpan(12), 106);
                c.Send(type, v);
                break;
            }
            case RtdeProtocol.SetupOutputs:
            {
                string[] names = Encoding.ASCII.GetString(c.Protocol >= 2 ? payload.AsSpan(8) : payload).Split(',');
                string[] types = names.Select(n => OutputType(n) ?? "NOT_FOUND").ToArray();
                bool ok = !types.Contains("NOT_FOUND");
                if (ok) { c.OutNames = names; c.OutTypes = types; }
                byte[] t = Encoding.ASCII.GetBytes(string.Join(",", types));
                c.Send(type, c.Protocol >= 2 ? [(byte)(ok ? 1 : 0), .. t] : t);
                break;
            }
            case RtdeProtocol.SetupInputs:
            {
                string[] names = Encoding.ASCII.GetString(payload).Split(',');
                string[] types;
                int id = 0;
                lock (sync)
                {
                    InputSetups++;
                    types = names.Select(n =>
                        InputType(n) is not string t ? "NOT_FOUND"
                        : ForeignClaims.Contains(n) || (claims.TryGetValue(n, out var owner) && owner != c) ? "IN_USE"
                        : t).ToArray();
                    if (!types.Contains("NOT_FOUND") && !types.Contains("IN_USE"))
                    {
                        id = c.Inputs.Count + 1;
                        c.Inputs[id] = (names, types);
                        foreach (var n in names) claims[n] = c;
                    }
                }
                c.Send(type, [(byte)id, .. Encoding.ASCII.GetBytes(string.Join(",", types))]);
                break;
            }
            case RtdeProtocol.Start:
            {
                lock (sync) if (c.Inputs.Count > 0) StartsWithInputs++;
                bool ok = c.OutNames is not null;
                c.Send(type, [(byte)(ok ? 1 : 0)]);
                c.Streaming = ok;
                break;
            }
            case RtdeProtocol.Pause:
                c.Streaming = false;
                c.Send(type, [1]);
                break;
            case RtdeProtocol.DataPackage:
            {
                if (!c.Inputs.TryGetValue(payload[0], out var recipe)) break;
                var values = new double[recipe.Names.Length];
                int at = 1;
                for (int i = 0; i < values.Length; i++)
                {
                    if (recipe.Types[i] == "DOUBLE") { values[i] = BinaryPrimitives.ReadDoubleBigEndian(payload.AsSpan(at)); at += 8; }
                    else { values[i] = BinaryPrimitives.ReadInt32BigEndian(payload.AsSpan(at)); at += 4; }
                }
                lock (sync)
                {
                    Packages.Add(new InputPackage(c.Id, recipe.Names, values));
                    if (!FreezeInputs)
                    {
                        for (int i = 0; i < values.Length; i++)
                        {
                            var m = Regex.Match(recipe.Names[i], @"^input_(int|double)_register_(\d+)$");
                            int n = int.Parse(m.Groups[2].Value);
                            if (m.Groups[1].Value == "int") inInts[n] = (int)values[i];
                            else inDoubles[n] = values[i];
                        }
                    }
                }
                break;
            }
        }
    }

    void CycleLoop()
    {
        var row = new List<byte>(512);
        while (!stop.IsCancellationRequested)
        {
            Thread.Sleep(4);
            long now = MonoClock.Now;
            List<(Conn C, byte[] Data)> outgoing = [];
            lock (sync)
            {
                double dt = lastCycle == 0 ? 0 : MonoClock.SecondsBetween(lastCycle, now);
                lastCycle = now;
                if (program is { Alive: true } p)
                {
                    string? exit = p.Step(inDoubles, inInts, outInts, now);
                    if (exit is not null) ExitReason = exit;
                    if (p.Running) for (int j = 0; j < 6; j++) q[j] += p.Qd[j] * dt;
                }
                foreach (var c in conns)
                {
                    if (!c.Streaming || c.OutNames is null) continue;
                    row.Clear();
                    if (c.Protocol >= 2) row.Add(1);
                    foreach (var n in c.OutNames) AddValue(row, n, now);
                    outgoing.Add((c, row.ToArray()));
                }
            }
            foreach (var (c, data) in outgoing)
            {
                try { c.Send(RtdeProtocol.DataPackage, data); }
                catch { /* closed */ }
            }
        }
    }

    void AddValue(List<byte> row, string name, long now)
    {
        bool running = program is { Alive: true, Running: true };
        switch (name)
        {
            case "timestamp": D(row, MonoClock.SecondsBetween(t0, now)); return;
            case "actual_q": foreach (var v in q) D(row, v); return;
            case "actual_qd": for (int j = 0; j < 6; j++) D(row, running ? program!.Qd[j] : 0); return;
            case "actual_TCP_pose": foreach (var v in new[] { 0.5, 0.1, 0.4, 0, 3.14, 0 }) D(row, v); return;
            case "robot_mode": I(row, RobotMode); return;
            case "safety_mode": I(row, SafetyMode); return;
            case "runtime_state": I(row, program is { Alive: true } || OtherProgramRunning ? 2 : 1); return;
            case "speed_scaling": D(row, 1.0); return;
            case "target_speed_fraction": D(row, SpeedFraction); return;
        }
        var m = Regex.Match(name, @"^output_(int|double)_register_(\d+)$");
        int n = int.Parse(m.Groups[2].Value);
        if (m.Groups[1].Value == "int") I(row, outInts[n]);
        else D(row, 0);
    }

    static void D(List<byte> row, double v)
    {
        Span<byte> b = stackalloc byte[8];
        BinaryPrimitives.WriteDoubleBigEndian(b, v);
        row.AddRange(b.ToArray());
    }

    static void I(List<byte> row, int v)
    {
        Span<byte> b = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(b, v);
        row.AddRange(b.ToArray());
    }

    // ------------------------------------------------------------------------------------------------ secondary 30002

    void ServeSecondary(TcpClient client)
    {
        client.ReceiveTimeout = 3000;
        var stream = client.GetStream();
        var bytes = new MemoryStream();
        var buffer = new byte[4096];
        try
        {
            int n;
            while ((n = stream.Read(buffer, 0, buffer.Length)) > 0) bytes.Write(buffer, 0, n);
        }
        catch
        {
            // timeout: take what arrived
        }
        string text = Encoding.ASCII.GetString(bytes.ToArray());
        lock (sync)
        {
            Scripts.Add(text);
            if (!RunScripts) return;
            if (program is not null) program.Alive = false;   // a new program replaces the running one
            OtherProgramRunning = false;
            program = FakeProgram.Parse(text);
            program?.Start(inInts, outInts, MonoClock.Now);
            if (program is null) ExitReason = "script not understood by the fake";
        }
    }

    // ------------------------------------------------------------------------------------------------ dashboard 29999

    void ServeDashboard(TcpClient client)
    {
        client.ReceiveTimeout = 5000;
        var stream = client.GetStream();
        var reader = new StreamReader(stream, Encoding.ASCII);
        void Say(string line)
        {
            var b = Encoding.ASCII.GetBytes(line + "\n");
            stream.Write(b, 0, b.Length);
        }
        Say("Connected: Universal Robots Dashboard Server");
        while (reader.ReadLine() is string line)
        {
            lock (sync) DashboardCommands.Add(line);
            bool alive;
            lock (sync) alive = program is { Alive: true };
            switch (line)
            {
                case "robotmode": Say("Robotmode: " + RobotModes.RobotModeName(RobotMode)); break;
                case "safetymode": Say("Safetymode: " + RobotModes.SafetyModeName(SafetyMode)); break;
                case "programState": Say(alive || OtherProgramRunning ? "PLAYING <unnamed>" : "STOPPED <unnamed>"); break;
                case "running": Say(alive || OtherProgramRunning ? "Program running: true" : "Program running: false"); break;
                case "PolyscopeVersion": Say($"URSoftware {Major}.{Minor}.{Bugfix}.106339 (Jun 08 2022)"); break;
                case "get robot model": Say(Model); break;
                case "get serial number": Say("2017300000"); break;
                case "quit": Say("Disconnected"); return;
                default: Say($"could not understand: '{line}'"); break;
            }
        }
    }

    public void Dispose()
    {
        stop.Cancel();
        rtde.Stop();
        secondary.Stop();
        dashboard?.Stop();
        lock (sync) foreach (var c in conns) c.Client.Dispose();
        List<Thread> all;
        lock (threads) all = [.. threads];
        foreach (var t in all) t.Join(TimeSpan.FromSeconds(1));
    }
}

/// <summary>
/// The teleop program as the fake runs it: parsed from the generated URScript (register indices, session, limits),
/// then one <see cref="Step"/> per fake controller cycle with the same rules, timed by the wall clock.
/// </summary>
sealed class FakeProgram
{
    public int Session, D, I, O;
    public double HaltAfter, ExitAfter, Vmax;
    public bool Alive = true, Running;
    public UrHaltReason Reason = UrHaltReason.Start;
    public readonly double[] Qd = new double[6];
    int lastCounter, lastToken, heartbeat;
    long lastChange;

    public static FakeProgram? Parse(string script)
    {
        static string? G(string text, string pattern) => Regex.Match(text, pattern) is { Success: true } m ? m.Groups[1].Value : null;
        static double N(string? s) => double.Parse(s!, CultureInfo.InvariantCulture);
        try
        {
            var p = new FakeProgram
            {
                Session = int.Parse(G(script, @"session_id = (\d+)")!),
                I = int.Parse(G(script, @"counter = read_input_integer_register\((\d+)\)")!),
                D = int.Parse(G(script, @"qd = \[read_input_float_register\((\d+)\)")!),
                O = int.Parse(G(script, @"write_output_integer_register\((\d+), heartbeat\)")!),
                HaltAfter = N(G(script, @"halt_after = ([0-9.]+)")),
                ExitAfter = N(G(script, @"exit_after = ([0-9.]+)")),
                Vmax = N(G(script, @"vmax = ([0-9.]+)")),
            };
            // The other registers must sit where the controller writes them.
            bool consistent =
                script.Contains($"read_input_integer_register({p.I + 1}) != session_id") &&
                script.Contains($"rearm_token = read_input_integer_register({p.I + 2})") &&
                script.Contains($"cmd = read_input_integer_register({p.I + 3})") &&
                script.Contains($"read_input_float_register({p.D + 5})]") &&
                script.Contains($"rtde_set_watchdog(\"input_int_register_{p.I}\"") &&
                script.Contains("speedj(qd, acc, steptime)") &&
                script.TrimEnd().EndsWith("end", StringComparison.Ordinal);
            return consistent ? p : null;
        }
        catch
        {
            return null;
        }
    }

    public void Start(int[] ints, int[] outs, long now)
    {
        for (int k = 0; k < 4; k++) outs[O + k] = 0;
        lastCounter = ints[I];
        lastToken = ints[I + 2];
        lastChange = now;
        outs[O + 1] = Session;
        outs[O + 2] = (int)UrProgramState.Halted;
        outs[O + 3] = (int)UrHaltReason.Start;
    }

    /// <summary>One cycle; returns the exit reason when the program ends.</summary>
    public string? Step(double[] doubles, int[] ints, int[] outs, long now)
    {
        int counter = ints[I];
        if (counter != lastCounter)
        {
            lastCounter = counter;
            lastChange = now;
        }
        double silent = MonoClock.SecondsBetween(lastChange, now);
        int cmd = ints[I + 3];
        int token = ints[I + 2];
        for (int j = 0; j < 6; j++) Qd[j] = doubles[D + j];
        string? exit = silent >= ExitAfter ? "no new counter" : cmd == 2 ? "exit command" : ints[I + 1] != Session ? "session changed" : null;
        if (exit is null)
        {
            if (!Running && token != lastToken && cmd == 1 && silent < HaltAfter)
            {
                Running = true;
                Reason = UrHaltReason.None;
                outs[O + 2] = (int)UrProgramState.Running;
                outs[O + 3] = 0;
            }
            if (Running)
            {
                var why = silent >= HaltAfter ? UrHaltReason.NoNewCommand
                    : cmd != 1 ? UrHaltReason.HoldCommand
                    : Math.Sqrt(Qd.Sum(v => v * v)) > Vmax ? UrHaltReason.SpeedCap
                    : UrHaltReason.None;
                if (why != UrHaltReason.None)
                {
                    Running = false;
                    Reason = why;
                    outs[O + 2] = (int)UrProgramState.Halted;
                    outs[O + 3] = (int)why;
                }
            }
        }
        lastToken = token;
        outs[O] = ++heartbeat;
        if (exit is null) return null;
        Running = false;
        Alive = false;
        for (int k = 0; k < 4; k++) outs[O + k] = 0;
        return exit;
    }
}
