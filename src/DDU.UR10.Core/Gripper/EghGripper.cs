using System.Globalization;
using DDU.UR10.Core.Time;

namespace DDU.UR10.Core.Gripper;

/// <summary>
/// The real SCHUNK EGH over a TURCK FEN20-4IOL IO-Link master (Modbus TCP). C# port of ur_cell's EGH driver
/// (urcell/egh/driver.py) and of the keeper of the ROS node (real/nodes/egh_driver.py); behaviour in
/// docs/reference/teleop_spec.md section 5.
/// <para>
/// One background thread (the keeper) owns the Modbus connection and does all the work: it connects (an attempt at
/// most every 2 s), takes the gripper over (writes STOP, watches 0.6 s that nobody else writes the outputs, and
/// acknowledges an ERROR state, which moves nothing), reads the status every 20 ms, re-writes the last output every
/// 0.12 s, and compares the outputs with its last write before every refresh and at least every 0.5 s. If they
/// differ, another controller writes the gripper: the keeper lets go (writes nothing more, keeps reading) and refuses
/// commands until <see cref="TryAcknowledge"/>. Commands queued by the public methods run on the same thread.
/// </para>
/// <para>
/// Ginger's TURCK keeps its outputs when the writer stops (output watchdog 0x1120 = 0 ms), so STOP is left in the
/// outputs on every exit path: <see cref="Dispose"/>, a fault of the keeper, and the take-over after every
/// (re)connect. A running command is ended with a controlled STOP handshake. Command code 0 (FastStop) is never
/// written.
/// </para>
/// All public members return at once, never throw (the constructor throws for invalid arguments) and are thread-safe.
/// </summary>
public sealed class EghGripper : IGripper
{
    enum Link { Down, Connecting, TakingOver, Up, ReadOnly }

    enum Kind { Close, Open, MoveTo, Stop, Enable, Acknowledge, TakeBack, AcknowledgeAfterConnect }

    sealed record Request(Kind Kind, int ForcePercent = 50, double WidthMm = double.NaN);

    public const double ReconnectIntervalS = 2.0;
    public const double KeepS = 0.02;               // status read period while idle
    public const double GripTimeoutS = 3.0;
    public const double ReleaseTimeoutS = 3.0;
    public const double PositionTimeoutS = 3.0;
    public const double ReferenceTimeoutS = 15.0;
    public const string AnotherControllerMessage = "another controller drives the gripper";
    const string NoDataMessage = "no valid data from the EGH (unplugged or no power?)";
    static readonly int[] Forces = [50, 75, 100];

    readonly object gate = new();
    readonly EghDriver driver;
    readonly string host;
    readonly int port;
    readonly Thread thread;
    readonly CancellationTokenSource stopping = new();
    readonly AutoResetEvent wake = new(false);
    readonly ManualResetEventSlim abort = new(false);
    volatile TurckDiagnostics? diagnostics;

    // guarded by gate
    Link link = Link.Down;
    string otherMaster = "";        // not empty: another controller writes the outputs; refuse until TryAcknowledge
    Request? pending;
    Request? running;
    string lastResult = "";
    string connectError = "";
    EghCommandResult? lastCommand;
    int forcePercent = 50;
    GripperAction? lastAction;
    long nextConnect;
    bool disposed;

    /// <summary>Starts the keeper thread, which connects at once. Use 127.0.0.1 and the simulator's port for tests.</summary>
    /// <param name="host">TURCK IP (Ginger: 192.168.1.252).</param>
    /// <param name="port">Modbus TCP port.</param>
    /// <param name="unitId">Modbus unit id.</param>
    /// <param name="ioLinkPort">TURCK IO-Link port the EGH is plugged into (1..4).</param>
    /// <param name="openWidthMm">Opening between the inserts at jaw position 0 (78 mm with the AUB fingers).</param>
    /// <param name="strokeMm">Stroke per jaw.</param>
    public EghGripper(string host, int port = 502, byte unitId = 1, int ioLinkPort = 1, double openWidthMm = 78.0,
        double strokeMm = 40.0)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(host);
        if (port is < 1 or > 65535) throw new ArgumentOutOfRangeException(nameof(port));
        if (ioLinkPort is < 1 or > 4) throw new ArgumentOutOfRangeException(nameof(ioLinkPort));
        if (!(openWidthMm > 0)) throw new ArgumentOutOfRangeException(nameof(openWidthMm));
        if (!(strokeMm > 0)) throw new ArgumentOutOfRangeException(nameof(strokeMm));
        this.host = host;
        this.port = port;
        OpenWidthMm = openWidthMm;
        driver = new EghDriver(host, port, unitId, ioLinkPort, openWidthMm, strokeMm);
        thread = new Thread(Run) { IsBackground = true, Name = $"DDU UR10 EGH gripper {host}" };
        thread.Start();
    }

    public string Description => port == 502 ? $"SCHUNK EGH via TURCK {host}" : $"SCHUNK EGH via TURCK {host}:{port}";

    public double OpenWidthMm { get; }

    public string Host => host;

    public int Port => port;

    /// <summary>TURCK settings read after the last connect (output watchdog, connection mode, ...); null before.</summary>
    public TurckDiagnostics? Diagnostics => diagnostics;

    /// <summary>The last decoded status, or null when not connected.</summary>
    public EghStatus? LastStatus => driver.Latest?.Status;

    /// <summary>The last finished command with its outcome, unclamped width and duration; null before the first.</summary>
    public EghCommandResult? LastCommand { get { lock (gate) return lastCommand; } }

    /// <summary>One line per connection change and per finished command. Raised on the keeper thread; handlers must
    /// return quickly (exceptions they throw are swallowed).</summary>
    public event Action<string>? Logged;

    /// <summary>Grip force for the next close. Any value is snapped to the nearest of 50, 75 and 100 %.</summary>
    public int ForcePercent
    {
        get { lock (gate) return forcePercent; }
        set { lock (gate) forcePercent = Forces.MinBy(f => Math.Abs(f - (long)value)); }
    }

    public GripperSnapshot Snapshot
    {
        get
        {
            lock (gate)
            {
                var snapshot = Build();
                bool holding = snapshot is { Connected: true, Busy: false } && lastAction == GripperAction.Close &&
                    lastCommand is { Outcome: EghOutcome.Gripped } held && Math.Abs(held.WidthMm - snapshot.WidthMm) <= EghPlan.HeldJitterMm;
                return snapshot with { LastAction = lastAction, Holding = holding };
            }
        }
    }

    GripperSnapshot Build()
    {
        {
            {
                bool busy = pending is not null || running is not null;
                if (disposed) return new GripperSnapshot(false, double.NaN, false, false, GripperLevel.Offline, "closed", lastResult);
                EghStatus? st = link == Link.Down ? null : driver.Latest?.Status;
                double width = st is { DataValid: true } s ? DisplayWidth(driver.WidthMm(s.PositionMm)) : double.NaN;
                switch (link)
                {
                    case Link.Down:
                        return new GripperSnapshot(false, double.NaN, busy, false, GripperLevel.Offline, "not connected", lastResult);
                    case Link.Connecting or Link.TakingOver:   // a retry after a failed attempt is still "not connected"
                        return new GripperSnapshot(false, width, busy, false, GripperLevel.Offline,
                            connectError == "" ? "connecting" : "not connected", lastResult);
                    case Link.ReadOnly:
                        return new GripperSnapshot(false, width, busy, false, GripperLevel.Error, AnotherControllerMessage, lastResult);
                }
                if (st is not { DataValid: true } status)
                    return new GripperSnapshot(false, double.NaN, busy, false, GripperLevel.Error, NoDataMessage, lastResult);
                var level = status.Status == 3 && status.Referenced ? GripperLevel.Ok
                    : status.Status == 0 ? GripperLevel.Error : GripperLevel.Warning;
                string message = status.Referenced || status.Status == 0 ? status.StatusName : status.StatusName + ", not referenced";
                bool ready = !busy && status.Referenced && status.Status != 0;
                return new GripperSnapshot(true, width, busy, ready, level, message, lastResult);
            }
        }
    }

    double DisplayWidth(double widthMm) => Math.Clamp(widthMm, 0.0, OpenWidthMm);

    static string Mm(double value) => value.ToString("F1", CultureInfo.InvariantCulture);

    // ------------------------------------------------------------------ public commands

    /// <summary>Close = GRIP with <see cref="ForcePercent"/> until it holds something or closes; Open = RELEASE to the
    /// end stop. Refused (false and a reason) when busy, not referenced, in error, not connected or another controller
    /// drives the gripper.</summary>
    public bool TryStart(GripperAction action, out string reason)
    {
        try
        {
            lock (gate)
            {
                if (!CanCommand(needReady: true, out reason)) return false;
                pending = action == GripperAction.Close ? new Request(Kind.Close, forcePercent) : new Request(Kind.Open);
                lastAction = action;
                lastResult = Progress(pending);
            }
            Wake();
            return true;
        }
        catch (Exception e)
        {
            reason = "internal error: " + e.Message;
            return false;
        }
    }

    /// <summary>Moves the EMPTY jaws to an opening between the inserts (POSITION, always full speed: never to grip).</summary>
    public bool TryMoveTo(double widthMm, out string reason)
    {
        try
        {
            lock (gate)
            {
                if (!(widthMm >= 0 && widthMm <= OpenWidthMm))
                {
                    reason = $"the width must be between 0 and {Mm(OpenWidthMm)} mm";
                    return false;
                }
                if (!CanCommand(needReady: true, out reason)) return false;
                pending = new Request(Kind.MoveTo, WidthMm: widthMm);
                lastResult = Progress(pending);
            }
            Wake();
            return true;
        }
        catch (Exception e)
        {
            reason = "internal error: " + e.Message;
            return false;
        }
    }

    /// <summary>Aborts a running command with a controlled STOP handshake (force kept); when idle, runs a STOP
    /// handshake. Does nothing while not connected or while another controller drives the gripper.</summary>
    public void Stop()
    {
        try
        {
            lock (gate)
            {
                if (disposed || link != Link.Up || otherMaster != "") return;
                if (running is not null)
                {
                    abort.Set();
                    return;
                }
                pending = new Request(Kind.Stop);   // replaces a queued command that has not started yet
                lastResult = Progress(pending);
            }
            Wake();
        }
        catch
        {
            // never throws
        }
    }

    /// <summary>Acknowledges (up to two times, 0.2 s apart) and runs the reference move (the jaws drive to the end
    /// stop; up to 15 s). The caller has asked the user whether the jaws are empty. Progress shows in
    /// <see cref="GripperSnapshot.LastResult"/> while <see cref="GripperSnapshot.Busy"/>.</summary>
    public bool TryEnable(out string reason)
    {
        try
        {
            lock (gate)
            {
                if (!CanCommand(needReady: false, out reason)) return false;
                pending = new Request(Kind.Enable);
                lastResult = Progress(pending);
            }
            Wake();
            return true;
        }
        catch (Exception e)
        {
            reason = "internal error: " + e.Message;
            return false;
        }
    }

    /// <summary>Acknowledges an alarm. After another controller was detected it first takes the gripper back
    /// (writes STOP and watches 0.6 s again): stop the other controller before calling this.</summary>
    public bool TryAcknowledge(out string reason)
    {
        try
        {
            lock (gate)
            {
                if (disposed)
                {
                    reason = "the gripper driver is closed";
                    return false;
                }
                if (otherMaster != "")
                {
                    if (pending is not null || running is not null)
                    {
                        reason = "the last command is still running";
                        return false;
                    }
                    if (link == Link.ReadOnly)
                    {
                        pending = new Request(Kind.TakeBack);
                        lastResult = Progress(pending);
                    }
                    else if (link == Link.Down)
                    {
                        otherMaster = "";   // the next connect takes the gripper over again
                        nextConnect = 0;
                        lastResult = "the gripper is taken over when the connection is back";
                    }
                    else
                    {
                        reason = "connecting to the gripper: try again";
                        return false;
                    }
                    reason = "";
                }
                else
                {
                    if (!CanCommand(needReady: false, out reason)) return false;
                    pending = new Request(Kind.Acknowledge);
                    lastResult = Progress(pending);
                }
            }
            Wake();
            return true;
        }
        catch (Exception e)
        {
            reason = "internal error: " + e.Message;
            return false;
        }
    }

    /// <summary>Stops the keeper: a running command ends with a STOP handshake, STOP is left in the outputs (unless
    /// another controller drives the gripper), the connection closes. Waits up to about 2 s.</summary>
    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            pending = null;
        }
        try
        {
            abort.Set();
            stopping.Cancel();
            wake.Set();
        }
        catch
        {
            // never throws
        }
        if (Thread.CurrentThread != thread) thread.Join(TimeSpan.FromSeconds(2));
    }

    bool CanCommand(bool needReady, out string reason)
    {
        reason = "";
        if (disposed) reason = "the gripper driver is closed";
        else if (otherMaster != "") reason = AnotherControllerMessage + ": stop it, then acknowledge";
        else if (link is Link.Connecting or Link.TakingOver && connectError == "") reason = "connecting to the gripper";
        else if (link != Link.Up) reason = connectError == "" ? "not connected" : "not connected: " + connectError;
        else if (driver.Latest?.Status is not { DataValid: true } st) reason = NoDataMessage;
        else if (pending is not null || running is not null) reason = "the last command is still running";
        else if (needReady && st.Status == 0) reason = "the gripper is in error: enable it (acknowledge and reference)";
        else if (needReady && !st.Referenced) reason = "the gripper is not referenced: enable it first";
        return reason == "";
    }

    void Wake()
    {
        try { wake.Set(); }
        catch (ObjectDisposedException) { }
    }

    void Log(string text)
    {
        try { Logged?.Invoke(text); }
        catch { }
    }

    // ------------------------------------------------------------------ texts

    string Progress(Request r) => r.Kind switch
    {
        Kind.Close => $"closing ({r.ForcePercent} %)...",
        Kind.Open => "opening...",
        Kind.MoveTo => $"moving to {Mm(r.WidthMm)} mm...",
        Kind.Stop => "stopping...",
        Kind.Enable => "enabling...",
        Kind.Acknowledge => "acknowledging...",
        Kind.TakeBack => "taking the gripper back...",
        Kind.AcknowledgeAfterConnect => "acknowledging after connecting...",
        _ => "",
    };

    /// <summary>Teleop texts (gamepad_teleop.py on_grip_done, teleop_spec.md 5.1) with the width clamped to
    /// 0..open width, as the ROS result's position was.</summary>
    string ResultText(Request r, EghCommandResult res)
    {
        bool known = !double.IsNaN(res.WidthMm);
        double width = known ? DisplayWidth(res.WidthMm) : double.NaN;
        string mm = Mm(width);
        string reason = res.Message == "" ? res.Outcome.ToString() : res.Message;
        switch (r.Kind)
        {
            case Kind.Close:
                if (res.Outcome == EghOutcome.Error || !known) return "close failed: " + reason;
                if (width < 1.0) return "closed, nothing between the inserts";
                if (res.Stalled) return $"holding something {mm} mm wide";
                return res.Outcome == EghOutcome.Timeout ? $"stopped at {mm} mm (timeout)" : $"stopped at {mm} mm";
            case Kind.Open:
                if (res.Outcome == EghOutcome.Error || !known) return "open failed: " + reason;
                if (res.ReachedGoal) return $"open, {mm} mm";
                if (res.Outcome == EghOutcome.Aborted) return $"stopped at {mm} mm";
                return res.Outcome == EghOutcome.Timeout ? $"not fully open: {mm} mm (timeout)" : $"not fully open: {mm} mm";
            case Kind.MoveTo:
                if (res.Outcome == EghOutcome.Error || !known) return "move failed: " + reason;
                if (res.Outcome == EghOutcome.Positioned) return $"at {mm} mm";
                return res.Outcome == EghOutcome.Timeout ? $"stopped at {mm} mm (timeout)" : $"stopped at {mm} mm";
            case Kind.Stop:
                return res.Outcome == EghOutcome.Error || !known ? "stop failed: " + reason : $"stopped at {mm} mm";
            case Kind.Enable:
                if (res.Outcome == EghOutcome.Ok) return "enabled: acknowledged and referenced";
                if (res.Outcome == EghOutcome.Aborted) return known ? $"enable stopped at {mm} mm: not referenced" : "enable stopped: not referenced";
                return "enable failed: " + reason;
            case Kind.AcknowledgeAfterConnect:
                return res.Outcome == EghOutcome.Ok ? "acknowledged after connecting" : "acknowledge after connecting failed: " + reason;
            default:
                return res.Outcome == EghOutcome.Ok ? "acknowledged" : "acknowledge failed: " + reason;
        }
    }

    // ------------------------------------------------------------------ keeper thread

    void Run()
    {
        var token = stopping.Token;
        try
        {
            Log($"gripper keeper started ({Description})");
            while (!token.IsCancellationRequested)
            {
                try
                {
                    Step(token);
                }
                catch (Exception e) when (!token.IsCancellationRequested)
                {
                    OnFault(e, token);
                }
                catch
                {
                    // stopping
                }
            }
        }
        catch
        {
            // a background thread must never throw (it would end Rhino)
        }
        finally
        {
            Exit();
        }
    }

    void Step(CancellationToken token)
    {
        if (!driver.LinkUp)
        {
            LinkLost();
            long wait;
            lock (gate) wait = nextConnect - MonoClock.Now;
            if (wait > 0)
            {
                wake.WaitOne(TimeSpan.FromSeconds(Math.Min(0.1, MonoClock.ToSeconds(wait))));
                return;
            }
            ConnectAndTakeOver(token);
            return;
        }
        var request = TakeNext();
        if (request is not null)
        {
            Execute(request, token);
            return;
        }
        Poll();
        wake.WaitOne(TimeSpan.FromSeconds(KeepS));
    }

    /// <summary>The connection is gone (a communication error closed it, or it never came up).</summary>
    void LinkLost()
    {
        string? log = null;
        lock (gate)
        {
            if (link != Link.Down)
            {
                link = Link.Down;
                log = "gripper connection lost" + (lastResult == "" ? "" : ": " + lastResult);
            }
            if (pending is not null)
            {
                if (pending.Kind == Kind.TakeBack) otherMaster = "";   // the reconnect takes the gripper over
                else lastResult = Progress(pending).TrimEnd('.') + " failed: not connected";
                pending = null;
            }
        }
        if (log is not null) Log(log);
    }

    void ConnectAndTakeOver(CancellationToken token)
    {
        bool readOnly;
        lock (gate)
        {
            nextConnect = MonoClock.Now + MonoClock.FromSeconds(ReconnectIntervalS);
            link = Link.Connecting;
            readOnly = otherMaster != "";
        }
        try
        {
            var diag = driver.Connect(token);
            diagnostics = diag;
            if (readOnly)
            {
                lock (gate) link = Link.ReadOnly;
                Log("gripper connected, read-only: " + AnotherControllerMessage);
                return;
            }
            lock (gate) link = Link.TakingOver;
            driver.TakeOver(token);
            if (token.IsCancellationRequested) return;
            bool error = driver.Latest?.Status is { Status: 0 };
            lock (gate)
            {
                link = Link.Up;
                connectError = "";
                if (error) pending = new Request(Kind.AcknowledgeAfterConnect);   // no motion
                if (pending is not null) lastResult = Progress(pending);
                else if (lastResult.StartsWith("no connection", StringComparison.Ordinal)
                         || lastResult.StartsWith("communication error", StringComparison.Ordinal)) lastResult = "connected";
            }
            Log(string.Create(CultureInfo.InvariantCulture,
                $"gripper connected and taken over ({Description}): map version {diag.MapVersion}, output watchdog {diag.OutputWatchdogMs} ms, connection mode {diag.ConnectionMode}, connection timeout {diag.ConnectionTimeoutS} s"));
        }
        catch (OverruledException e)
        {
            lock (gate)
            {
                otherMaster = e.Message;
                lastResult = e.Message;
                link = driver.LinkUp ? Link.ReadOnly : Link.Down;
            }
            Log($"gripper: {e.Message} (outputs {Hex(e.Found)})");
        }
        catch (Exception e) when (!token.IsCancellationRequested)
        {
            driver.Close();
            string text = "no connection: " + e.Message;
            bool changed;
            lock (gate)
            {
                link = Link.Down;
                connectError = e.Message;
                changed = lastResult != text;
                lastResult = text;
            }
            if (changed) Log("gripper " + text);
        }
    }

    Request? TakeNext()
    {
        lock (gate)
        {
            var r = pending;
            if (r is null || disposed) return null;
            pending = null;
            if (link == Link.ReadOnly && r.Kind != Kind.TakeBack) return null;
            running = r;
            abort.Reset();
            lastResult = Progress(r);
            return r;
        }
    }

    void SetProgress(Request r, string text)
    {
        lock (gate)
            if (ReferenceEquals(running, r)) lastResult = "enabling: " + text + "...";
    }

    void Execute(Request r, CancellationToken token)
    {
        string text = Progress(r).TrimEnd('.') + " failed: internal error";
        try
        {
            EghCommandResult res = r.Kind switch
            {
                Kind.Close => driver.Grip(r.ForcePercent, null, 5.0, GripTimeoutS, abort),
                Kind.Open => driver.Release(ReleaseTimeoutS, abort),
                Kind.MoveTo => driver.MoveToWidth(r.WidthMm, PositionTimeoutS, abort),
                Kind.Stop => driver.Stop(),
                Kind.Enable => driver.Enable(ReferenceTimeoutS, abort, p => SetProgress(r, p)),
                Kind.TakeBack => TakeBack(token),
                _ => driver.Acknowledge(),
            };
            text = ResultText(r, res);
            bool overruled = !driver.Owner && driver.LinkUp;
            lock (gate)
            {
                lastCommand = res;
                if (overruled)
                {
                    link = Link.ReadOnly;
                    otherMaster = r.Kind == Kind.TakeBack ? res.Message : EghDriver.TookOver;
                    text = otherMaster;
                }
            }
            Log(string.Create(CultureInfo.InvariantCulture,
                $"gripper {res.Command}: {res.Outcome}{(res.Message == "" ? "" : $" ({res.Message})")}, width {res.WidthMm:F1} mm, {res.DurationS:F2} s -> {text}"));
        }
        finally
        {
            lock (gate)
            {
                lastResult = text;
                running = null;
            }
        }
    }

    /// <summary>TryAcknowledge after another controller: take the gripper over again, then acknowledge.</summary>
    EghCommandResult TakeBack(CancellationToken token)
    {
        try
        {
            driver.TakeOver(token);
        }
        catch (GripperFaultException e)   // OverruledException: still somebody else
        {
            driver.LetGo();
            return new EghCommandResult("take back", EghOutcome.Error, double.NaN, 0, e.Message);
        }
        lock (gate)
        {
            otherMaster = "";
            link = Link.Up;
        }
        Log("gripper taken back");
        return driver.Acknowledge();
    }

    void Poll()
    {
        try
        {
            bool readOnly;
            lock (gate) readOnly = link == Link.ReadOnly;
            if (readOnly) driver.LetGo();   // never refresh or write while another controller drives the gripper
            driver.ReadStatus();
        }
        catch (OverruledException e)
        {
            lock (gate)
            {
                otherMaster = e.Message;
                lastResult = e.Message;
                link = Link.ReadOnly;
            }
            Log($"gripper: {e.Message} (outputs {Hex(e.Found)})");
        }
        catch (GripperFaultException e)
        {
            lock (gate) lastResult = e.Message;
            Log("gripper: " + e.Message);
            if (driver.LinkUp) wake.WaitOne(TimeSpan.FromSeconds(0.2));   // a Modbus exception reply: do not hammer
        }
    }

    /// <summary>An unexpected exception in the keeper (a bug): leave STOP in the outputs, drop the connection,
    /// reconnect (with a take-over) after the usual interval.</summary>
    void OnFault(Exception e, CancellationToken token)
    {
        try
        {
            if (driver.Owner) driver.WriteStopOutputs();
        }
        catch
        {
            // best effort
        }
        try { driver.Close(); }
        catch { }
        lock (gate)
        {
            link = Link.Down;
            running = null;
            pending = null;
            lastResult = "gripper driver fault: " + e.Message;
        }
        Log($"gripper driver fault: {e}");
        token.WaitHandle.WaitOne(TimeSpan.FromSeconds(ReconnectIntervalS));
    }

    void Exit()
    {
        try
        {
            if (driver.Owner)
            {
                driver.WriteStopOutputs();
                Log("gripper: STOP left in the outputs");
            }
        }
        catch
        {
            // best effort: the connection may be gone
        }
        try
        {
            driver.LetGo();
            driver.Close();
        }
        catch
        {
        }
        try
        {
            lock (gate)
            {
                link = Link.Down;
                running = null;
                pending = null;
            }
            Log("gripper keeper stopped");
        }
        catch
        {
        }
    }

    static string Hex(ushort[] words) => string.Join(" ", words.Select(w => w.ToString("X4", CultureInfo.InvariantCulture)));
}
