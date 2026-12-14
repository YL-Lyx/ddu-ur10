using System.Globalization;
using System.Net.Sockets;
using DDU.UR10.Core.Modbus;
using DDU.UR10.Core.Time;

namespace DDU.UR10.Core.Gripper;

/// <summary>A gripper command could not run or failed (driver.py GripperFault).</summary>
internal class GripperFaultException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>A handshake phase or a command did not complete in time (driver.py GripperTimeout).</summary>
internal sealed class GripperTimeoutException(string message) : GripperFaultException(message);

/// <summary>
/// The PDout registers do not hold this driver's last write: another Modbus client writes the outputs. The driver has
/// already let go (it writes nothing more) when this is thrown.
/// </summary>
internal sealed class OverruledException(string message, ushort[] found) : GripperFaultException(message)
{
    public ushort[] Found { get; } = found;
}

/// <summary>A running command was asked to stop.</summary>
internal sealed class AbortedException() : Exception("aborted by stop request");

/// <summary>One status read and when it was taken.</summary>
internal sealed record EghSample(long T, EghStatus Status);

/// <summary>
/// Port of ur_cell/urcell/egh/driver.py (EGHDriver: four-phase handshake, completion predicates, outcomes, enable,
/// acknowledge, stop) and of the LiveDriver part of real/nodes/egh_driver.py (output refresh, take-over, "another
/// master" check). Not thread-safe: only the <see cref="EghGripper"/> keeper thread calls it, except
/// <see cref="Latest"/>.
/// <para>Every PDout write goes through <see cref="WriteRaw"/>, which refuses command code 0 (FastStop): the C# driver
/// has no fast stop at all. Writes happen only while the driver owns the outputs (between <see cref="TakeOver"/> and
/// <see cref="LetGo"/>); <see cref="Connect"/> writes nothing.</para>
/// </summary>
internal sealed class EghDriver : IDisposable
{
    // driver.py
    public const double PollS = 0.01;
    public const double EchoTimeoutS = 0.3;
    public const double SettleMinS = 0.15;          // ignore stale flags of the previous command after the handshake
    public const double ReferenceSettleS = 0.3;
    public const int StableReads = 2;
    // real/nodes/egh_driver.py
    public const double RepeatS = 0.12;             // re-write the last output when it is older than this
    public const double OtherCheckS = 0.5;          // compare PDout with the last write at least this often
    public const double TakeOverS = 0.6;            // watch time after writing STOP when taking the gripper over

    public const string TakeOverRefused =
        "another controller is driving the gripper (the SCHUNK plug-in on the pendant? a ur_cell script?). Stop it, then acknowledge";
    public const string TookOver = "another controller took over the gripper. Stop it, then acknowledge";

    static readonly ushort StopWord = EghProtocol.ControlWord0(EghProtocol.CmdStop);

    readonly string host;
    readonly int port;
    readonly byte unitId;
    readonly int ioLinkPort;
    readonly ushort pdinAddress;
    readonly ushort pdoutAddress;
    readonly ushort[] output = [StopWord, 0, 0, 0];   // what this driver last wrote to PDout
    ModbusTcpClient? client;
    bool owner;
    long outputT;
    long nextOtherCheck;
    volatile EghSample? latest;

    public EghDriver(string host, int port, byte unitId, int ioLinkPort, double openWidthMm, double strokeMm)
    {
        this.host = host;
        this.port = port;
        this.unitId = unitId;
        this.ioLinkPort = ioLinkPort;
        pdinAddress = EghProtocol.PdinAddress(ioLinkPort);
        pdoutAddress = EghProtocol.PdoutAddress(ioLinkPort);
        OpenWidthMm = openWidthMm;
        StrokeMm = strokeMm;
    }

    public double OpenWidthMm { get; }
    public double StrokeMm { get; }

    /// <summary>The last status read, from any thread. Null when not connected.</summary>
    public EghSample? Latest => latest;

    public bool LinkUp => client?.Connected == true;

    /// <summary>True while this driver writes the outputs (taken over, not let go, connected).</summary>
    public bool Owner => owner && LinkUp;

    public double WidthMm(double positionMm) => OpenWidthMm - 2.0 * positionMm;

    public double PositionForWidth(double widthMm) => (OpenWidthMm - widthMm) / 2.0;

    // ------------------------------------------------------------------ connection

    /// <summary>Opens the connection and reads the TURCK diagnostics and the status. Writes NOTHING.</summary>
    public TurckDiagnostics Connect(CancellationToken cancel)
    {
        Close();
        var c = new ModbusTcpClient(host, port, unitId);
        try
        {
            c.Connect(cancel);
        }
        catch (Exception e) when (e is IOException or SocketException)
        {
            c.Dispose();
            throw new GripperFaultException(e.Message, e);
        }
        catch
        {
            c.Dispose();
            throw;
        }
        client = c;
        var diagnostics = new TurckDiagnostics(
            ReadParameter(EghProtocol.RegMapVersion),
            ReadParameter(EghProtocol.RegOutputWatchdog),
            ReadParameter(EghProtocol.RegConnectionMode),
            ReadParameter(EghProtocol.RegConnectionTimeout));
        var st = ReadStatus();
        if (!st.DataValid)
            throw new GripperFaultException(
                $"the TURCK reports port data not valid (DVS = 0): is the EGH plugged into IO-Link port {ioLinkPort} and powered?");
        return diagnostics;
    }

    public void Close()
    {
        owner = false;
        latest = null;
        var c = client;
        client = null;
        c?.Dispose();
    }

    public void Dispose() => Close();

    /// <summary>Writes STOP (code 8 without execute: hold, no motion), then watches for <see cref="TakeOverS"/> that
    /// nobody else writes the outputs. Throws <see cref="OverruledException"/> (after letting go) if somebody does.</summary>
    public void TakeOver(CancellationToken cancel)
    {
        owner = true;
        WriteOutputs([StopWord, 0, 0, 0]);
        nextOtherCheck = MonoClock.Now + MonoClock.FromSeconds(OtherCheckS);
        long end = MonoClock.Now + MonoClock.FromSeconds(TakeOverS);
        try
        {
            while (MonoClock.Now < end && !cancel.IsCancellationRequested)
            {
                ReadStatus();
                CheckOwnership();
                cancel.WaitHandle.WaitOne(TimeSpan.FromSeconds(0.02));
            }
        }
        catch (OverruledException e)
        {
            throw new OverruledException(TakeOverRefused, e.Found);
        }
    }

    /// <summary>Stops writing (no refresh, no STOP); reads still work.</summary>
    public void LetGo() => owner = false;

    /// <summary>Exit path: leaves STOP in the outputs (the TURCK keeps them when its output watchdog is 0).</summary>
    public void WriteStopOutputs() => WriteOutputs([StopWord, 0, 0, 0]);

    // ------------------------------------------------------------------ Modbus access

    ModbusTcpClient Client => client ?? throw new GripperFaultException("not connected");

    static bool IsCommunication(Exception e) =>
        e is IOException or SocketException or InvalidDataException or ObjectDisposedException;

    static GripperFaultException Communication(Exception e) => new("communication error: " + e.Message, e);

    ushort[] ReadInput(ushort address, ushort count)
    {
        try { return Client.ReadInputRegisters(address, count); }
        catch (Exception e) when (IsCommunication(e)) { throw Communication(e); }
    }

    ushort[] ReadHolding(ushort address, ushort count)
    {
        try { return Client.ReadHoldingRegisters(address, count); }
        catch (Exception e) when (IsCommunication(e)) { throw Communication(e); }
    }

    /// <summary>A TURCK parameter, as holding register first and input register second (as ur_cell does).</summary>
    int? ReadParameter(ushort address)
    {
        try { return Client.ReadHoldingRegisters(address, 1)[0]; }
        catch (ModbusException) { }
        catch (Exception e) when (IsCommunication(e)) { throw Communication(e); }
        try { return Client.ReadInputRegisters(address, 1)[0]; }
        catch (ModbusException) { return null; }
        catch (Exception e) when (IsCommunication(e)) { throw Communication(e); }
    }

    /// <summary>Reads the status. While owning the outputs it first checks that PDout still holds the last write
    /// (at least every <see cref="OtherCheckS"/> and before every refresh) and re-writes the last output when it is
    /// older than <see cref="RepeatS"/>.</summary>
    public EghStatus ReadStatus()
    {
        if (owner)
        {
            long now = MonoClock.Now;
            bool refresh = now - outputT > MonoClock.FromSeconds(RepeatS);
            if (refresh || now >= nextOtherCheck)
            {
                nextOtherCheck = now + MonoClock.FromSeconds(OtherCheckS);
                CheckOwnership();   // never overwrite another writer's output unnoticed
                if (refresh) WriteRaw(output);
            }
        }
        ushort basic = ReadInput(EghProtocol.RegBasic, 1)[0];
        ushort[] words = ReadInput(pdinAddress, 4);
        var st = EghStatus.Decode(basic, words, ioLinkPort);
        latest = new EghSample(MonoClock.Now, st);
        return st;
    }

    /// <summary>Throws <see cref="OverruledException"/> (after letting go) if PDout differs from the last write.</summary>
    void CheckOwnership()
    {
        ushort[] found = ReadHolding(pdoutAddress, 4);
        if (found.AsSpan().SequenceEqual(output)) return;
        owner = false;
        throw new OverruledException(TookOver, found);
    }

    void WriteOutputs(ushort[] values)
    {
        if (!owner) throw new GripperFaultException("not writing: this driver does not own the gripper outputs");
        WriteRaw(values);
    }

    /// <summary>The only place that writes to the TURCK.</summary>
    void WriteRaw(ReadOnlySpan<ushort> values)
    {
        if (values.Length != 4) throw new GripperFaultException("PDout is written as 4 words");
        if (((values[0] >> 8) & 0x7F) == EghProtocol.CmdFastStop)
            throw new GripperFaultException("refusing to write command code 0 (FastStop)");
        try { Client.WriteRegisters(pdoutAddress, values); }
        catch (Exception e) when (IsCommunication(e)) { throw Communication(e); }
        values.CopyTo(output);
        outputT = MonoClock.Now;
    }

    // ------------------------------------------------------------------ handshake

    static void Pause(ManualResetEventSlim? abort)
    {
        if (abort is null) Thread.Sleep(TimeSpan.FromSeconds(PollS));
        else abort.Wait(TimeSpan.FromSeconds(PollS));
    }

    EghStatus Wait(Func<EghStatus, bool> done, double timeoutS, string what, ManualResetEventSlim? abort, int stableReads = 1)
    {
        long end = MonoClock.Now + MonoClock.FromSeconds(timeoutS);
        int hits = 0;
        while (true)
        {
            var st = ReadStatus();
            hits = done(st) ? hits + 1 : 0;
            if (hits >= stableReads) return st;
            if (abort?.IsSet == true) throw new AbortedException();
            if (MonoClock.Now > end)
                throw new GripperTimeoutException(
                    string.Create(CultureInfo.InvariantCulture, $"timeout after {timeoutS:F2} s waiting for {what}"));
            Pause(abort);
        }
    }

    /// <summary>Reads the status every <see cref="PollS"/> for a while (keeps the refresh and the display going).</summary>
    void Hold(double seconds, ManualResetEventSlim? abort)
    {
        long end = MonoClock.Now + MonoClock.FromSeconds(seconds);
        while (MonoClock.Now < end)
        {
            if (abort?.IsSet == true) throw new AbortedException();
            ReadStatus();
            Pause(abort);
        }
    }

    /// <summary>Four-phase handshake: parameters with execute 0, execute 1 (rising edge), wait for the echo 1,
    /// execute 0 (command kept), wait for the echo 0. Each echo within <see cref="EchoTimeoutS"/>.</summary>
    void Handshake(int command, int forceCode = 0, double targetMm = 0.0, int direction = 0)
    {
        if (command == EghProtocol.CmdFastStop) throw new GripperFaultException("refusing to send command code 0 (FastStop)");
        var st = ReadStatus();
        if (!st.DataValid) throw new GripperFaultException("port data not valid (DVS = 0)");
        if (st.ProcessCommand)   // execute = 1 left over from an interrupted handshake
        {
            WriteOutputs([(ushort)(output[0] & ~EghProtocol.ExecuteBit), output[1], output[2], output[3]]);
            Wait(s => !s.ProcessCommand, EchoTimeoutS, "the previous handshake to finish", null);
        }
        ushort word0 = EghProtocol.ControlWord0(command, direction: direction);
        ushort word1 = (ushort)((forceCode & 0x7) << 8);
        var (hi, lo) = EghProtocol.FloatToRegisters((float)targetMm);
        WriteOutputs([word0, word1, hi, lo]);                                          // parameters, execute 0
        WriteOutputs([(ushort)(word0 | EghProtocol.ExecuteBit), word1, hi, lo]);       // rising edge
        Wait(s => s.ProcessCommand, EchoTimeoutS, "process-command echo = 1", null);
        WriteOutputs([word0, word1, hi, lo]);                                          // execute 0, command kept
        Wait(s => !s.ProcessCommand, EchoTimeoutS, "process-command echo = 0", null);
    }

    EghStatus Run(int command, Func<EghStatus, bool> done, double motionTimeoutS, ManualResetEventSlim? abort,
        int forceCode = 0, double targetMm = 0.0, double settleS = SettleMinS)
    {
        Handshake(command, forceCode, targetMm);
        Hold(settleS, abort);   // flags of the previous command may still be set
        return Wait(done, motionTimeoutS, $"{CommandName(command)} to complete", abort, StableReads);
    }

    static string CommandName(int command) => command switch
    {
        EghProtocol.CmdAcknowledge => "ACKNOWLEDGE",
        EghProtocol.CmdReference => "REFERENCE",
        EghProtocol.CmdRelease => "RELEASE",
        EghProtocol.CmdGrip => "GRIP",
        EghProtocol.CmdPosition => "POSITION",
        EghProtocol.CmdStop => "STOP",
        _ => $"command {command}",
    };

    EghCommandResult Result(EghOutcome outcome, EghStatus? st, string message = "") =>
        new("", outcome, st is { } s ? WidthMm(s.PositionMm) : double.NaN, 0, message);

    EghCommandResult Guarded(string command, Func<EghCommandResult> body)
    {
        long t0 = MonoClock.Now;
        EghCommandResult res;
        try
        {
            res = body();
        }
        catch (AbortedException)
        {
            SafeStop();
            res = Result(EghOutcome.Aborted, null, "aborted by stop request; gripper stopped (force kept)");
        }
        catch (GripperTimeoutException e)
        {
            SafeStop();
            res = Result(EghOutcome.Timeout, null, e.Message);
        }
        catch (GripperFaultException e)   // also OverruledException: no STOP, the driver has let go
        {
            res = Result(EghOutcome.Error, null, e.Message);
        }
        res = res with { Command = command, DurationS = MonoClock.SecondsBetween(t0, MonoClock.Now) };
        if (double.IsNaN(res.WidthMm))
        {
            try { res = res with { WidthMm = WidthMm(ReadStatus().PositionMm) }; }
            catch (GripperFaultException) { }
        }
        return res;
    }

    void SafeStop()
    {
        try { Handshake(EghProtocol.CmdStop); }
        catch (GripperFaultException) { }
    }

    EghStatus RequireReady()
    {
        var st = ReadStatus();
        if (st.Status == 0) throw new GripperFaultException("the gripper is in ERROR state: enable it (acknowledge and reference)");
        if (!st.Referenced) throw new GripperFaultException("the gripper is not referenced: enable it first");
        return st;
    }

    // ------------------------------------------------------------------ commands

    public EghCommandResult Acknowledge() => Guarded("acknowledge", () =>
    {
        Handshake(EghProtocol.CmdAcknowledge);
        Hold(0.1, null);
        var st = ReadStatus();
        return st.Status != 0 ? Result(EghOutcome.Ok, st) : Result(EghOutcome.Error, st, "still in error after acknowledge");
    });

    /// <summary>Power-up sequence: acknowledge (twice if needed, 0.2 s apart), then reference. Referencing drives the
    /// jaws to the mechanical end stop: the caller has confirmed that the jaws are empty. Unlike driver.py, a stop
    /// request also aborts the reference run.</summary>
    public EghCommandResult Enable(double referenceTimeoutS, ManualResetEventSlim? abort, Action<string>? progress) =>
        Guarded("enable", () =>
        {
            for (int i = 0; i < 2; i++)
            {
                if (ReadStatus().Status != 0) break;
                progress?.Invoke("acknowledging");
                Handshake(EghProtocol.CmdAcknowledge);
                Hold(0.2, abort);
            }
            var st = ReadStatus();
            if (st.Status == 0)
                throw new GripperFaultException("the gripper stays in ERROR after two acknowledges: check power and the IO-Link events");
            progress?.Invoke("referencing, the jaws drive to the end stop");
            st = Run(EghProtocol.CmdReference, s => s.Referenced && (s.Success || s.Status == 0), referenceTimeoutS, abort,
                settleS: ReferenceSettleS);
            if (st.Status == 0 || !st.Referenced) return Result(EghOutcome.Error, st, "referencing failed");
            return Result(EghOutcome.Ok, st, "acknowledged and referenced");
        });

    public EghCommandResult Grip(int forcePercent, double? expectedWidthMm, double toleranceMm, double timeoutS,
        ManualResetEventSlim? abort)
    {
        string command = $"grip {forcePercent} %";
        if (forcePercent is not (50 or 75 or 100))
            return Result(EghOutcome.Error, null, "the force must be 50, 75 or 100 %") with { Command = command };
        return Guarded(command, () =>
        {
            RequireReady();
            var st = Run(EghProtocol.CmdGrip, s => s.Blocked || s.Success || s.Status == 0, timeoutS, abort,
                forceCode: EghProtocol.ForceCode(forcePercent));
            double width = WidthMm(st.PositionMm);
            if (st.Status == 0) return Result(EghOutcome.Error, st, "the gripper went to ERROR during the grip");
            if (st.Success && st.Blocked && !st.EndStop)
            {
                if (expectedWidthMm is double expected && Math.Abs(width - expected) > toleranceMm)
                    return Result(EghOutcome.GrippedWrongWidth, st, string.Create(CultureInfo.InvariantCulture,
                        $"holding something {width:F1} mm wide, expected {expected:F1} +- {toleranceMm:F1} mm"));
                return Result(EghOutcome.Gripped, st);
            }
            if (st.Blocked && st.EndStop && !st.Success) return Result(EghOutcome.NoPart, st, "the jaws closed on nothing");
            return Result(EghOutcome.Unknown, st, "unexpected flag combination");
        });
    }

    public EghCommandResult Release(double timeoutS, ManualResetEventSlim? abort) => Guarded("release", () =>
    {
        RequireReady();
        var st = Run(EghProtocol.CmdRelease, s => s.Success || s.Blocked || s.Status == 0, timeoutS, abort);
        if (st.Status == 0) return Result(EghOutcome.Error, st, "the gripper went to ERROR during the release");
        if (st.Success && st.EndStop) return Result(EghOutcome.Released, st);
        if (st.Blocked && !st.Success) return Result(EghOutcome.Blocked, st, "the release was blocked before the end stop");
        return Result(EghOutcome.Unknown, st, "unexpected flag combination");
    });

    /// <summary>Moves the EMPTY jaws to an opening (command 5 always runs at full speed: never use it to grip).</summary>
    public EghCommandResult MoveToWidth(double widthMm, double timeoutS, ManualResetEventSlim? abort)
    {
        string command = string.Create(CultureInfo.InvariantCulture, $"move to {widthMm:F1} mm");
        double position = PositionForWidth(widthMm);
        if (!(position >= 0.0 && position <= StrokeMm))
            return Result(EghOutcome.Error, null, string.Create(CultureInfo.InvariantCulture,
                $"width {widthMm:F1} mm outside 0..{OpenWidthMm:F1} mm")) with { Command = command };
        return Guarded(command, () =>
        {
            RequireReady();
            var st = Run(EghProtocol.CmdPosition, s => s.Success || s.Blocked || s.Status == 0, timeoutS, abort,
                targetMm: position);
            if (st.Status == 0 || (st.Blocked && !st.Success))
                return Result(EghOutcome.Error, st, "the move was blocked: the drive is off, acknowledge needed");
            return Result(EghOutcome.Positioned, st);
        });
    }

    /// <summary>Controlled stop (command 8), grip force kept.</summary>
    public EghCommandResult Stop() => Guarded("stop", () =>
    {
        Handshake(EghProtocol.CmdStop);
        return Result(EghOutcome.Ok, null);
    });
}
