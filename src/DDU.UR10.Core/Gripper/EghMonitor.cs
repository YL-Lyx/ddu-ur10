using DDU.UR10.Core.Modbus;
using DDU.UR10.Core.Time;

namespace DDU.UR10.Core.Gripper;

public enum EghMonitorStatus { Stopped, Connecting, Reading, Faulted }

/// <summary>TURCK FEN20-4IOL settings read once after connecting. Null where the module refused the read.</summary>
public sealed record TurckDiagnostics(int? MapVersion, int? OutputWatchdogMs, int? ConnectionMode, int? ConnectionTimeoutS)
{
    /// <summary>Connection mode bit 0: only one Modbus client may write outputs.</summary>
    public bool? OnlyOneWriter => ConnectionMode is int m ? (m & 1) != 0 : null;
}

/// <summary>One gripper reading. <see cref="Output"/> is what the current writer last put in PDout (read back, never written).</summary>
public sealed record EghReading(long T, EghStatus Status, ushort[] Output)
{
    public int OutputCommand => (Output[0] >> 8) & 0x7F;
    public bool OutputExecute => (Output[0] & EghProtocol.ExecuteBit) != 0;
    public double OutputTargetMm => EghProtocol.RegistersToFloat(Output[2], Output[3]);
}

/// <summary>
/// Read-only EGH status over the TURCK (Modbus function 3 and 4 only; nothing is ever written, so the gripper cannot move
/// and the writer that owns it, such as ur_cell or the ROS driver, is not disturbed). Polls on its own thread and reconnects.
/// </summary>
public sealed class EghMonitor : IDisposable
{
    readonly string host;
    readonly int port;
    readonly byte unitId;
    readonly int ioLinkPort;
    readonly TimeSpan period;
    readonly object gate = new();
    CancellationTokenSource? cancel;
    Thread? thread;
    ModbusTcpClient? client;
    volatile EghReading? latest;
    volatile EghMonitorStatus status = EghMonitorStatus.Stopped;
    volatile string? lastError;
    long reads;

    public EghMonitor(string host, int port = 502, byte unitId = 1, int ioLinkPort = 1, double rateHz = 20)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(host);
        if (ioLinkPort is < 1 or > 4) throw new ArgumentOutOfRangeException(nameof(ioLinkPort));
        this.host = host;
        this.port = port;
        this.unitId = unitId;
        this.ioLinkPort = ioLinkPort;
        period = TimeSpan.FromSeconds(1 / rateHz);
    }

    public string Host => host;
    public EghReading? Latest => latest;
    public EghMonitorStatus Status => status;
    public string? LastError => lastError;
    public TurckDiagnostics? Diagnostics { get; private set; }
    public long Reads => Interlocked.Read(ref reads);

    public void Start()
    {
        lock (gate)
        {
            if (thread is not null) return;
            cancel = new CancellationTokenSource();
            var token = cancel.Token;
            thread = new Thread(() => Run(token)) { IsBackground = true, Name = $"DDU UR10 EGH monitor {host}" };
            status = EghMonitorStatus.Connecting;
            thread.Start();
        }
    }

    public void Stop()
    {
        Thread? t;
        lock (gate)
        {
            t = thread;
            if (t is null) return;
            cancel?.Cancel();
            client?.Dispose();
            thread = null;
        }
        t.Join(TimeSpan.FromSeconds(3));
        cancel?.Dispose();
        cancel = null;
        status = EghMonitorStatus.Stopped;
    }

    public void Dispose() => Stop();

    void Run(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                status = EghMonitorStatus.Connecting;
                using var c = new ModbusTcpClient(host, port, unitId);
                c.Connect(token);
                lock (gate)
                {
                    if (token.IsCancellationRequested) return;
                    client = c;
                }
                Diagnostics = new TurckDiagnostics(
                    ReadParameter(c, EghProtocol.RegMapVersion),
                    ReadParameter(c, EghProtocol.RegOutputWatchdog),
                    ReadParameter(c, EghProtocol.RegConnectionMode),
                    ReadParameter(c, EghProtocol.RegConnectionTimeout));
                lastError = null;
                Poll(c, token);
            }
            catch (Exception e) when (!token.IsCancellationRequested)
            {
                lastError = e.Message;
                status = EghMonitorStatus.Faulted;
                token.WaitHandle.WaitOne(TimeSpan.FromSeconds(2));
            }
            catch
            {
                // stopping
            }
            finally
            {
                lock (gate) client = null;
            }
        }
    }

    /// <summary>A TURCK parameter, as holding register first and input register second (as ur_cell does).</summary>
    static int? ReadParameter(ModbusTcpClient c, ushort address)
    {
        try { return c.ReadHoldingRegisters(address, 1)[0]; }
        catch (ModbusException) { }
        try { return c.ReadInputRegisters(address, 1)[0]; }
        catch (ModbusException) { return null; }
    }

    void Poll(ModbusTcpClient c, CancellationToken token)
    {
        long next = MonoClock.Now;
        long step = MonoClock.FromSeconds(period.TotalSeconds);
        while (!token.IsCancellationRequested)
        {
            ushort basic = c.ReadInputRegisters(EghProtocol.RegBasic, 1)[0];
            ushort[] pdin = c.ReadInputRegisters(EghProtocol.PdinAddress(ioLinkPort), 4);
            ushort[] pdout = c.ReadHoldingRegisters(EghProtocol.PdoutAddress(ioLinkPort), 4);
            latest = new EghReading(MonoClock.Now, EghStatus.Decode(basic, pdin, ioLinkPort), pdout);
            Interlocked.Increment(ref reads);
            status = EghMonitorStatus.Reading;

            next += step;
            long wait = next - MonoClock.Now;
            if (wait < 0) next = MonoClock.Now;   // fell behind: do not burst
            else if (token.WaitHandle.WaitOne(TimeSpan.FromSeconds(MonoClock.ToSeconds(wait)))) return;
        }
    }
}
