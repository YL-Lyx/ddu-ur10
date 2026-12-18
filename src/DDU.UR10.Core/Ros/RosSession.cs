using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using DDU.UR10.Core.Kinematics;

namespace DDU.UR10.Core.Ros;

/// <summary>A ROS setup the plugin can connect to. Only "sim" exists in phase 1.</summary>
/// <param name="Name">"sim".</param>
/// <param name="Uri">rosbridge of this profile.</param>
/// <param name="DomainId">ROS_DOMAIN_ID inside DDU-UR10-ROS2 (for the status text).</param>
public sealed record RosProfile(string Name, Uri Uri, int DomainId)
{
    /// <summary>Simulated UR10 + EGH (mock hardware), MoveIt and rosbridge in DDU-UR10-ROS2. Never moves a robot.</summary>
    public static readonly RosProfile Sim = new("sim", RosEnvironment.SimUri, 20);

    public static bool TryParse(string? text, out RosProfile profile)
    {
        profile = Sim;
        return string.IsNullOrWhiteSpace(text) || text.Trim().Equals("sim", StringComparison.OrdinalIgnoreCase)
                                              || text.Trim().Equals("simulation", StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>Where a <see cref="RosSession"/> runs ROS. <see cref="WslRosHost"/> is DDU-UR10-ROS2; tests use a fake.</summary>
public interface IRosHost
{
    RosEnvironmentStatus Check();

    /// <summary>Starts the profile; null if it cannot be started from here.</summary>
    IRosProcess? Start(RosProfile profile, Action<string> onOutput);

    /// <summary>Stops what <see cref="Start"/> started.</summary>
    void Stop(RosProfile profile);
}

/// <summary>A started ROS profile (the wsl.exe process).</summary>
public interface IRosProcess : IDisposable
{
    bool HasExited { get; }
}

/// <summary>DDU-UR10-ROS2 in WSL.</summary>
public sealed class WslRosHost : IRosHost
{
    public static readonly WslRosHost Instance = new();

    public RosEnvironmentStatus Check() => RosEnvironment.Check();

    public IRosProcess? Start(RosProfile profile, Action<string> onOutput) =>
        profile.Name == "sim" ? new ProcessHandle(RosEnvironment.StartSim(onOutput)) : null;

    public void Stop(RosProfile profile) => RosEnvironment.Stop();

    sealed class ProcessHandle(Process process) : IRosProcess
    {
        public bool HasExited
        {
            get
            {
                try { return process.HasExited; }
                catch (InvalidOperationException) { return true; }
            }
        }

        public void Dispose() => process.Dispose();
    }
}

public enum RosSessionState
{
    /// <summary>Not running.</summary>
    Off,
    /// <summary>Looking for a running bridge, else at WSL and DDU-UR10-ROS2.</summary>
    Checking,
    /// <summary>Started DDU-UR10-ROS2's profile; waiting for its bridge.</summary>
    Starting,
    Connecting,
    /// <summary>Connected to the bridge; waiting until move_group offers its services.</summary>
    WaitingForMoveIt,
    Ready,
    /// <summary>The connection broke; reconnecting.</summary>
    Lost,
    /// <summary>Stopped with a problem (see <see cref="RosSession.Status"/>).</summary>
    Failed,
}

/// <summary>
/// One ROS profile seen from the plugin: starts DDU-UR10-ROS2 if no bridge answers, connects over rosbridge, waits for
/// MoveIt, keeps the newest /joint_states, reconnects when the connection breaks, and stops DDU-UR10-ROS2 again only if
/// it started it. Shared by all ROS components of a profile through <see cref="RosSessions"/>.
/// Thread-safe; events are raised on background threads.
/// </summary>
public sealed class RosSession : IDisposable
{
    public static readonly TimeSpan StartTimeout = TimeSpan.FromSeconds(120);
    public static readonly TimeSpan MoveItTimeout = TimeSpan.FromSeconds(120);
    public const int JointStateThrottleMs = 40;

    /// <summary>Relay answers slower than this are noted in the log.</summary>
    static readonly TimeSpan SlowCall = TimeSpan.FromSeconds(1);

    readonly IRosHost _host;
    readonly object _gate = new();
    readonly ConcurrentQueue<string> _log = new();
    readonly RosbridgeClient _client;
    readonly RosSubscription _joints;
    readonly RosSubscription _relayAnswers;
    // At most this many MoveIt calls in flight: move_group's request queues hold 10 by default, and a request pushed
    // out of a full queue is never answered.
    readonly SemaphoreSlim _callGate = new(6, 6);
    readonly ConcurrentDictionary<string, (string Service, TaskCompletionSource<JsonElement> Answer)> _relayCalls = new();
    readonly string _relayPrefix = "gh-" + Guid.NewGuid().ToString("N")[..12] + ":";
    long _relayIds;
    volatile bool _relay;
    CancellationTokenSource? _cts;
    Task? _loop;
    IRosProcess? _process;
    StreamWriter? _logFile;
    TaskCompletionSource? _disconnected;
    RosJointState? _latest;
    long _jointMessages, _latestTicks;

    public RosSession(RosProfile profile, IRosHost? host = null)
    {
        Profile = profile;
        _host = host ?? WslRosHost.Instance;
        _client = new RosbridgeClient(profile.Uri);
        _client.StateChanged += s =>
        {
            if (s != RosConnectionState.Disconnected) return;
            _disconnected?.TrySetResult();
            DropRelay($"lost the connection to {profile.Uri}");
        };
        _joints = _client.Subscribe("/joint_states", "sensor_msgs/msg/JointState", OnJoints, JointStateThrottleMs);
        // queue_length 0: the bridge sends every answer as it comes (a queue of 1 would drop answers in a burst).
        _relayAnswers = _client.Subscribe(MoveIt.RelayResponseTopic, MoveIt.RelayMessageType, OnRelayAnswer, 0, 0);
        _client.Advertise(MoveIt.RelayRequestTopic, MoveIt.RelayMessageType);
    }

    public RosProfile Profile { get; }
    public RosSessionState State { get; private set; } = RosSessionState.Off;
    public string Status { get; private set; } = "off";

    /// <summary>True while this session's own start of DDU-UR10-ROS2 is running (it stops it again).</summary>
    public bool StartedEnvironment { get; private set; }

    /// <summary>Counts the times the session became <see cref="RosSessionState.Ready"/>: a new value means a new
    /// connection, maybe to a restarted MoveIt with an empty planning scene.</summary>
    public int Generation { get; private set; }

    /// <summary>Raised when <see cref="State"/> or <see cref="Status"/> changes.</summary>
    public event Action? Changed;

    int _sceneVersion;

    /// <summary>Counts the planning scene changes made through this session. IK, state checks and plans depend on the
    /// scene, so an answer given at an older version may be out of date. (Changes by other ROS tools are not seen.)</summary>
    public int SceneVersion => Volatile.Read(ref _sceneVersion);

    /// <summary>Raised after every <see cref="ApplySceneAsync"/>, on a background thread.</summary>
    public event Action? SceneChanged;

    /// <summary>Raised for every /joint_states message (at most every <see cref="JointStateThrottleMs"/> ms).</summary>
    public event Action? JointsReceived;

    public bool IsReady => State == RosSessionState.Ready;

    /// <summary>True when MoveIt is asked through the DDU MoveIt relay (fast), false when through rosbridge's
    /// call_service (works with any ROS 2 + MoveIt + rosbridge, but every call waits for DDS discovery).</summary>
    public bool UsesRelay => _relay;

    /// <summary>The newest /joint_states, or null.</summary>
    public RosJointState? LatestJoints => Volatile.Read(ref _latest);

    /// <summary>Seconds since the newest /joint_states arrived (infinity when none came yet).</summary>
    public double JointsAge
    {
        get
        {
            long t = Interlocked.Read(ref _latestTicks);
            return t == 0 ? double.PositiveInfinity : (Stopwatch.GetTimestamp() - t) / (double)Stopwatch.Frequency;
        }
    }

    public long JointMessages => Interlocked.Read(ref _jointMessages);

    /// <summary>Last lines DDU-UR10-ROS2 printed (when this session started it) and the session's own notes.</summary>
    public string[] RecentLog => [.. _log];

    /// <summary>The log file of the current start, or null.</summary>
    public string? LogPath { get; private set; }

    /// <summary>Starts the session in the background; does nothing while it is running.</summary>
    public void Start()
    {
        lock (_gate)
        {
            if (_loop is { IsCompleted: false }) return;
            _cts = new CancellationTokenSource();
            var ct = _cts.Token;
            _loop = Task.Run(() => RunAsync(ct));
        }
    }

    /// <summary>Disconnects and, if this session started DDU-UR10-ROS2, stops it. Waits at most a few seconds.</summary>
    public void Stop()
    {
        Task? loop;
        lock (_gate)
        {
            _cts?.Cancel();
            loop = _loop;
        }
        try { loop?.Wait(TimeSpan.FromSeconds(5)); } catch (AggregateException) { }
        try { _client.CloseAsync().Wait(TimeSpan.FromSeconds(3)); } catch (AggregateException) { }
        StopEnvironment();
        Set(RosSessionState.Off, "off");
    }

    public void Dispose()
    {
        Stop();
        _joints.Dispose();
        _relayAnswers.Dispose();
        _client.Dispose();
        lock (_gate) { _logFile?.Dispose(); _logFile = null; }
    }

    async Task RunAsync(CancellationToken ct)
    {
        try
        {
            Set(RosSessionState.Checking, $"looking for {Profile.Name} at {Profile.Uri}");
            if (!await PortOpenAsync(Profile.Uri, ct).ConfigureAwait(false))
            {
                var env = _host.Check();
                if (!env.Ready) { Set(RosSessionState.Failed, env.Problem ?? "DDU-UR10-ROS2 is not ready"); return; }
                ct.ThrowIfCancellationRequested();
                OpenLogFile();
                Note($"starting {RosEnvironment.DistroName} {env.DistroVersion} ({Profile.Name})");
                Set(RosSessionState.Starting, $"starting {RosEnvironment.DistroName} ({Profile.Name}); about 10 s");
                _process = _host.Start(Profile, Log);
                StartedEnvironment = _process is not null;
                if (_process is null) { Set(RosSessionState.Failed, $"profile {Profile.Name} cannot be started from Rhino"); return; }
            }
            else Note($"a bridge already answers at {Profile.Uri}: using it (not started here, so not stopped here)");

            bool first = true;
            while (!ct.IsCancellationRequested)
            {
                if (!await ConnectAsync(first ? StartTimeout : TimeSpan.FromMinutes(10), ct).ConfigureAwait(false)) return;
                if (!await WaitForMoveItAsync(ct).ConfigureAwait(false)) return;
                if (_client.State != RosConnectionState.Connected)
                {
                    first = false;
                    Set(RosSessionState.Lost, $"connection lost ({_client.LastError}); reconnecting");
                    continue;
                }
                _relay = await DetectRelayAsync(ct).ConfigureAwait(false);
                Generation++;
                Set(RosSessionState.Ready, $"ready: {Profile.Name} (ROS domain {Profile.DomainId}) at {Profile.Uri}" +
                    (StartedEnvironment ? ", started here" : "") + (_relay ? "" : "; without the DDU MoveIt relay (slower)"));
                await _disconnected!.Task.WaitAsync(ct).ConfigureAwait(false);
                first = false;
                Set(RosSessionState.Lost, $"connection lost ({_client.LastError}); reconnecting");
            }
        }
        catch (OperationCanceledException) { /* Stop */ }
        catch (Exception e)
        {
            Set(RosSessionState.Failed, $"{e.GetType().Name}: {e.Message}");
        }
    }

    async Task<bool> ConnectAsync(TimeSpan patience, CancellationToken ct)
    {
        var until = DateTime.UtcNow + patience;
        if (State != RosSessionState.Lost) Set(RosSessionState.Connecting, $"connecting to {Profile.Uri}");
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            _disconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                if (_client.State == RosConnectionState.Disconnected)
                    await _client.ConnectAsync(TimeSpan.FromSeconds(3), ct).ConfigureAwait(false);
                if (_client.State == RosConnectionState.Connected) return true;
            }
            catch (RosException) { /* not up yet */ }
            if (_process is { HasExited: true })
            {
                Set(RosSessionState.Failed, $"{RosEnvironment.DistroName} stopped: {LastLines(3)}");
                StopEnvironment();
                return false;
            }
            if (DateTime.UtcNow > until)
            {
                Set(RosSessionState.Failed, $"no rosbridge at {Profile.Uri} after {patience.TotalSeconds:0} s" +
                    (StartedEnvironment ? $"; last output: {LastLines(2)}" : ""));
                StopEnvironment();
                return false;
            }
            await Task.Delay(1000, ct).ConfigureAwait(false);
        }
    }

    async Task<bool> WaitForMoveItAsync(CancellationToken ct)
    {
        var until = DateTime.UtcNow + MoveItTimeout;
        Set(RosSessionState.WaitingForMoveIt, "connected; waiting for MoveIt");
        string[] missing = MoveIt.RequiredServices;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (_client.State != RosConnectionState.Connected) return true;   // the outer loop reconnects
            try
            {
                var services = await _client.CallServiceAsync("/rosapi/services", null, TimeSpan.FromSeconds(5), "rosapi_msgs/srv/Services", ct)
                    .ConfigureAwait(false);
                var have = services.GetProperty("services").EnumerateArray().Select(s => s.GetString()).ToHashSet();
                missing = MoveIt.RequiredServices.Where(s => !have.Contains(s)).ToArray();
                if (missing.Length == 0) return true;
            }
            catch (Exception e) when (e is RosException or TimeoutException) { /* rosapi starting */ }
            if (DateTime.UtcNow > until)
            {
                Set(RosSessionState.Failed, $"MoveIt did not start within {MoveItTimeout.TotalSeconds:0} s (missing {string.Join(", ", missing)})");
                StopEnvironment();
                return false;
            }
            await Task.Delay(1000, ct).ConfigureAwait(false);
        }
    }

    /// <summary>Asks the DDU MoveIt relay whether it runs and has every MoveIt service; a few tries, because the
    /// first messages on a new topic can be lost while DDS discovery finishes.</summary>
    async Task<bool> DetectRelayAsync(CancellationToken ct)
    {
        var until = DateTime.UtcNow + TimeSpan.FromSeconds(4);
        string answer = "no answer";
        while (DateTime.UtcNow < until && _client.State == RosConnectionState.Connected)
        {
            try
            {
                var values = await RelayAsync("ping", null, null, TimeSpan.FromMilliseconds(500), ct).ConfigureAwait(false);
                var have = values.GetProperty("services").EnumerateArray().Select(e => e.GetString()).ToHashSet();
                var missing = MoveIt.RelayedServices.Where(x => !have.Contains(x)).ToArray();
                if (missing.Length == 0)
                {
                    Note("DDU MoveIt relay: ready");
                    return true;
                }
                answer = "relay is missing " + string.Join(", ", missing);
            }
            catch (TimeoutException) { }
            catch (Exception e) when (e is RosException or KeyNotFoundException or InvalidOperationException) { answer = e.Message; }
            await Task.Delay(250, ct).ConfigureAwait(false);
        }
        Note($"DDU MoveIt relay: not used ({answer}); asking MoveIt with rosbridge's call_service");
        return false;
    }

    void OnRelayAnswer(JsonElement msg)
    {
        if (!msg.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.String) return;
        string text = data.GetString()!;
        if (!text.Contains(_relayPrefix, StringComparison.Ordinal)) return;   // another client's answer
        try
        {
            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            if (!root.TryGetProperty("id", out var id) || id.GetString() is not { } key || !_relayCalls.TryRemove(key, out var call)) return;
            if (root.TryGetProperty("result", out var ok) && ok.ValueKind == JsonValueKind.True)
                call.Answer.TrySetResult(root.TryGetProperty("values", out var v) ? v.Clone() : default);
            else
                call.Answer.TrySetException(new RosException($"{call.Service}: " +
                    (root.TryGetProperty("error", out var e) ? e.GetString() : "failed")));
        }
        catch (JsonException) { /* not ours */ }
    }

    void DropRelay(string why)
    {
        _relay = false;
        foreach (var key in _relayCalls.Keys)
            if (_relayCalls.TryRemove(key, out var call)) call.Answer.TrySetException(new RosException(why));
    }

    /// <summary>One request through the relay: <paramref name="args"/> for one call, or <paramref name="batch"/> for
    /// several of the same service (answered as one array, in order).</summary>
    async Task<JsonElement> RelayAsync(string service, JsonObject? args, JsonArray? batch, TimeSpan timeout, CancellationToken ct)
    {
        string id = _relayPrefix + Interlocked.Increment(ref _relayIds).ToString(CultureInfo.InvariantCulture);
        var answer = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        _relayCalls[id] = (service, answer);
        try
        {
            var request = new JsonObject { ["id"] = id, ["service"] = service };
            if (batch is not null) request["batch"] = batch;
            else if (args is not null) request["args"] = args.DeepClone();
            var watch = Stopwatch.StartNew();
            await _client.PublishAsync(MoveIt.RelayRequestTopic, new JsonObject { ["data"] = request.ToJsonString() }, ct).ConfigureAwait(false);
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(timeout);
            try
            {
                var values = await answer.Task.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
                if (watch.Elapsed > SlowCall) Note($"slow answer: {service} (id {id}) after {watch.Elapsed.TotalMilliseconds:0} ms");
                return values;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new TimeoutException($"{service}: no answer from the DDU MoveIt relay within {timeout.TotalSeconds:0.#} s");
            }
        }
        finally { _relayCalls.TryRemove(id, out _); }
    }

    /// <summary>Calls a MoveIt service through the relay when it runs, else with rosbridge's call_service. A relay
    /// that stops answering is dropped for the rest of the connection.</summary>
    async Task<JsonElement> CallAsync(string service, JsonObject args, TimeSpan timeout, string type, CancellationToken ct)
    {
        var client = Ready();
        if (!_relay)
        {
            await _callGate.WaitAsync(ct).ConfigureAwait(false);
            try { return await client.CallServiceAsync(service, args, timeout, type, ct).ConfigureAwait(false); }
            finally { _callGate.Release(); }
        }
        try { return await RelayAsync(service, args, null, timeout, ct).ConfigureAwait(false); }
        catch (TimeoutException)
        {
            await CheckRelayAsync(service, ct).ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>After a request that was not answered in time: keeps the relay when it answers a ping (then MoveIt was
    /// slow, not the relay), else asks with call_service from now on.</summary>
    async Task CheckRelayAsync(string service, CancellationToken ct)
    {
        if (!_relay) return;
        try
        {
            await RelayAsync("ping", null, null, TimeSpan.FromSeconds(1), ct).ConfigureAwait(false);
            Note($"{service}: MoveIt did not answer in time (the DDU MoveIt relay is fine)");
        }
        catch (Exception e) when (e is TimeoutException or InvalidOperationException)
        {
            _relay = false;
            Note($"DDU MoveIt relay: no answer to {service} nor to a ping; asking MoveIt with rosbridge's call_service from now on");
        }
    }

    void StopEnvironment()
    {
        IRosProcess? p;
        lock (_gate)
        {
            p = _process;
            _process = null;
        }
        if (p is null) return;
        try { _host.Stop(Profile); }
        catch (Exception e) { Note($"stopping {RosEnvironment.DistroName} failed: {e.Message}"); }
        p.Dispose();
        StartedEnvironment = false;
        Note($"stopped {RosEnvironment.DistroName}");
    }

    static async Task<bool> PortOpenAsync(Uri uri, CancellationToken ct)
    {
        using var tcp = new TcpClient();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(1.5));
        try
        {
            await tcp.ConnectAsync(uri.Host, uri.Port, timeout.Token).ConfigureAwait(false);
            return true;
        }
        catch (Exception e) when (e is SocketException or OperationCanceledException && !ct.IsCancellationRequested)
        {
            return false;
        }
    }

    void OnJoints(JsonElement msg)
    {
        RosJointState js;
        try { js = RosJointState.Parse(msg); }
        catch (Exception e) when (e is FormatException or KeyNotFoundException or InvalidOperationException) { return; }
        Volatile.Write(ref _latest, js);
        Interlocked.Exchange(ref _latestTicks, Stopwatch.GetTimestamp());
        Interlocked.Increment(ref _jointMessages);
        try { JointsReceived?.Invoke(); } catch (Exception) { /* a listener's bug must not stop the receive loop */ }
    }

    void Set(RosSessionState state, string status)
    {
        bool changed;
        lock (_gate)
        {
            changed = State != state || Status != status;
            State = state;
            Status = status;
        }
        if (!changed) return;
        Note($"[{state}] {status}");
        try { Changed?.Invoke(); } catch (Exception) { /* listener bug */ }
    }

    void OpenLogFile()
    {
        try
        {
            string folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DDU_UR10", "ros2", "logs");
            Directory.CreateDirectory(folder);
            string path = Path.Combine(folder, $"{Profile.Name}-{DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)}.log");
            lock (_gate)
            {
                _logFile?.Dispose();
                _logFile = new StreamWriter(path, append: false) { AutoFlush = true };
                LogPath = path;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* the log is a convenience */ }
    }

    void Note(string line) => Log("DDU: " + line);

    void Log(string line)
    {
        _log.Enqueue(line);
        while (_log.Count > 300 && _log.TryDequeue(out _)) { }
        lock (_gate)
        {
            try { _logFile?.WriteLine(line); }
            catch (Exception e) when (e is IOException or ObjectDisposedException) { }
        }
    }

    string LastLines(int n)
    {
        var lines = _log.Where(l => !l.StartsWith("DDU: ", StringComparison.Ordinal)).TakeLast(n).ToArray();
        return lines.Length == 0 ? "no output" : string.Join(" | ", lines);
    }

    // ---- MoveIt calls (throw RosException when not ready) -----------------------------------------------------------

    RosbridgeClient Ready() =>
        IsReady && _client.State == RosConnectionState.Connected ? _client : throw new RosException($"ROS is not ready: {Status}");

    public async Task<Pose[]> FkAsync(IReadOnlyList<double> arm, IEnumerable<string> links, CancellationToken ct = default) =>
        MoveIt.ParseFk(await CallAsync(MoveIt.ComputeFk, MoveIt.FkRequest(arm, links), TimeSpan.FromSeconds(5), MoveIt.ComputeFkType, ct)
            .ConfigureAwait(false));

    /// <summary>IK for the flange at <paramref name="flange"/> (metres, base frame).</summary>
    public async Task<IkSolution> IkAsync(Pose flange, IReadOnlyList<double> seed, bool avoidCollisions, double timeoutSeconds = 0.2,
        CancellationToken ct = default) =>
        MoveIt.ParseIk(await CallAsync(MoveIt.ComputeIk, MoveIt.IkRequest(flange, seed, avoidCollisions, timeoutSeconds),
            TimeSpan.FromSeconds(timeoutSeconds + 5), MoveIt.ComputeIkType, ct).ConfigureAwait(false));

    public async Task<StateValidity> CheckAsync(IReadOnlyList<double> arm, CancellationToken ct = default) =>
        MoveIt.ParseCheck(await CallAsync(MoveIt.CheckState, MoveIt.CheckRequest(arm), TimeSpan.FromSeconds(5),
            MoveIt.CheckStateType, ct).ConfigureAwait(false));

    /// <summary>Checks many poses: through the relay in batches (one message each way per batch), else four
    /// call_service calls in flight. Answers in the order of <paramref name="poses"/>.</summary>
    public async Task<StateValidity[]> CheckManyAsync(IReadOnlyList<IReadOnlyList<double>> poses, CancellationToken ct = default)
    {
        const int BatchSize = 1000;
        var results = new StateValidity[poses.Count];
        if (_relay)
        {
            Ready();
            try
            {
                for (int start = 0; start < poses.Count; start += BatchSize)
                {
                    int n = Math.Min(BatchSize, poses.Count - start);
                    var batch = new JsonArray();
                    for (int i = 0; i < n; i++) batch.Add(MoveIt.CheckRequest(poses[start + i]));
                    var answers = await RelayAsync(MoveIt.CheckState, null, batch, TimeSpan.FromSeconds(10 + 0.05 * n), ct).ConfigureAwait(false);
                    int k = 0;
                    foreach (var a in answers.EnumerateArray())
                    {
                        if (k >= n) break;
                        results[start + k++] = MoveIt.ParseCheck(a);
                    }
                    if (k != n) throw new RosException($"{MoveIt.CheckState}: {k} answers for {n} poses");
                }
                return results;
            }
            catch (TimeoutException)
            {
                await CheckRelayAsync(MoveIt.CheckState, ct).ConfigureAwait(false);
                throw;
            }
        }
        using var gate = new SemaphoreSlim(4);
        await Task.WhenAll(poses.Select(async (q, i) =>
        {
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try { results[i] = await CheckAsync(q, ct).ConfigureAwait(false); }
            finally { gate.Release(); }
        })).ConfigureAwait(false);
        return results;
    }

    /// <summary>
    /// Plans start → goal. <paramref name="speedScale"/> scales MoveIt's joint velocity and acceleration limits: it only
    /// sets the plan's timing (Robots re-times the targets), but Pilz LIN refuses lines that break the limits at full
    /// speed, so the default is low.
    /// </summary>
    public async Task<PlannedPath> PlanAsync(IReadOnlyList<double> start, IReadOnlyList<double> goal, string pipeline, string planner,
        double planningSeconds, double speedScale = 0.1, CancellationToken ct = default) =>
        MoveIt.ParsePlan(await CallAsync(MoveIt.Plan,
            MoveIt.PlanRequest(start, goal, pipeline, planner, planningSeconds, speedScale, speedScale),
            PlanTimeout(pipeline, planningSeconds), MoveIt.PlanType, ct).ConfigureAwait(false));

    /// <summary>How long to wait for a plan. CHOMP ignores the planning time: before it gives up, it tries five times
    /// with more and more iterations (36 s measured).</summary>
    internal static TimeSpan PlanTimeout(string pipeline, double planningSeconds) =>
        TimeSpan.FromSeconds(Math.Max(planningSeconds, pipeline == "chomp" ? 75 : 0) + 15);

    /// <summary>Removes and adds collision objects; afterwards <see cref="SceneVersion"/> counts up and
    /// <see cref="SceneChanged"/> is raised (also when MoveIt refused, so nobody keeps an answer that may be stale).</summary>
    public async Task<bool> ApplySceneAsync(IEnumerable<string> remove, IEnumerable<RosCollisionObject> add, CancellationToken ct = default)
    {
        try
        {
            return MoveIt.ParseSceneApplied(await CallAsync(MoveIt.ApplyScene, MoveIt.SceneRequest(remove, add),
                TimeSpan.FromSeconds(30), MoveIt.ApplySceneType, ct).ConfigureAwait(false));
        }
        finally
        {
            Interlocked.Increment(ref _sceneVersion);
            try { SceneChanged?.Invoke(); } catch (Exception) { /* listener bug */ }
        }
    }

    public async Task<PlannerPipeline[]> PlannersAsync(CancellationToken ct = default) =>
        MoveIt.ParsePlanners(await CallAsync(MoveIt.QueryPlanners, new JsonObject(), TimeSpan.FromSeconds(5),
            MoveIt.QueryPlannersType, ct).ConfigureAwait(false));
}

/// <summary>
/// One shared <see cref="RosSession"/> per profile. Every ROS Connect component holds a lease; the session stops (and
/// stops DDU-UR10-ROS2 if it started it) when the last lease is disposed.
/// </summary>
public static class RosSessions
{
    static readonly object Gate = new();
    static readonly Dictionary<string, (RosSession Session, int Leases)> Sessions = [];

    /// <summary>Test hook: the host new sessions use (default DDU-UR10-ROS2 in WSL).</summary>
    public static IRosHost Host { get; set; } = WslRosHost.Instance;

    public static RosSessionLease Acquire(RosProfile profile)
    {
        lock (Gate)
        {
            if (!Sessions.TryGetValue(profile.Name, out var entry) || entry.Session.Profile != profile)
                entry = (new RosSession(profile, Host), 0);
            Sessions[profile.Name] = (entry.Session, entry.Leases + 1);
            return new RosSessionLease(entry.Session);
        }
    }

    internal static void Release(RosSession session)
    {
        bool last;
        lock (Gate)
        {
            if (!Sessions.TryGetValue(session.Profile.Name, out var entry) || entry.Session != session) return;
            last = entry.Leases <= 1;
            if (last) Sessions.Remove(session.Profile.Name);
            else Sessions[session.Profile.Name] = (session, entry.Leases - 1);
        }
        if (last) session.Dispose();
    }
}

/// <summary>A hold on a shared <see cref="RosSession"/>. Dispose once.</summary>
public sealed class RosSessionLease : IDisposable
{
    int _disposed;

    internal RosSessionLease(RosSession session) => Session = session;

    public RosSession Session { get; }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0) RosSessions.Release(Session);
    }
}
