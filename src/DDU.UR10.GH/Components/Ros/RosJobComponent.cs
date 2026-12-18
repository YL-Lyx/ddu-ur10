using System.Diagnostics;
using DDU.UR10.Core.Ros;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Types;
using Rhino;

namespace DDU.UR10.GH.Components.Ros;

/// <summary>
/// Base of the ROS components that ask MoveIt something (FK, IK, Scene, Check, Plan). Input 0 is the Connection.
/// The question runs in the background, so Rhino never waits for ROS: while it runs the outputs are empty and the
/// component says "working"; when the answer comes the component solves again and shows it. The same inputs are not
/// asked twice; a new connection (MoveIt restarted) asks again. Works per iteration, so data trees work too.
/// </summary>
public abstract class RosJobComponent : GH_Component
{
    /// <summary>What to ask: <paramref name="Key"/> identifies the inputs; <paramref name="Work"/> runs off the UI thread.</summary>
    protected sealed record RosJob(string Key, Func<CancellationToken, Task<object>> Work);

    sealed class Slot
    {
        public string? Key;
        public bool Done;
        public object? Result;
        public Exception? Error;
        public double Seconds;
        public CancellationTokenSource? Cts;
    }

    readonly Dictionary<int, Slot> slots = [];

    /// <summary>Test hook: called on the UI thread when a job's answer is back (component, seconds the job took).</summary>
    internal static Action<RosJobComponent, double>? JobFinished;

    /// <summary>Test hook: called on the UI thread when a job starts (component, its key).</summary>
    internal static Action<RosJobComponent, string>? JobStarted;
    int iterations;
    bool expirePending;

    protected RosJobComponent(string name, string nickname, string description)
        : base(name, nickname, description, DDU_UR10Info.Tab, RosInputs.Subcategory)
    {
    }

    /// <summary>Reads the inputs; returns the job, or null after adding a runtime message.</summary>
    protected abstract RosJob? Prepare(IGH_DataAccess da, RosSession session);

    /// <summary>Sets the outputs from a finished job's result.</summary>
    protected abstract void Output(IGH_DataAccess da, object result);

    /// <summary>The word on the component while a job runs.</summary>
    protected virtual string Working => "working";

    /// <summary>True if the answer depends on MoveIt's planning scene (IK, Check, Plan): a scene change through the
    /// session (ROS Scene) asks again, without a wire between the components.</summary>
    protected virtual bool DependsOnScene => true;

    RosSession? watched;

    void Watch(RosSession? session)
    {
        if (session == watched) return;
        if (watched is not null) watched.SceneChanged -= OnSceneChanged;
        watched = session;
        if (watched is not null) watched.SceneChanged += OnSceneChanged;
    }

    void OnSceneChanged() => RhinoApp.InvokeOnUiThread((Action)Expire);

    protected static void ConnectionInput(GH_InputParamManager p) =>
        p.AddGenericParameter("Connection", "Connection", "From ROS Connect.", GH_ParamAccess.item);

    protected override void BeforeSolveInstance()
    {
        iterations = 0;
        base.BeforeSolveInstance();
    }

    protected sealed override void SolveInstance(IGH_DataAccess da)
    {
        iterations = Math.Max(iterations, da.Iteration + 1);
        IGH_Goo? connection = null;
        da.GetData(0, ref connection);
        var session = RosInputs.Session(connection, out string? error);
        if (session is null)
        {
            AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, error!);
            Message = "no ROS";
            return;
        }

        Message = "";   // no old result's message on inputs that cannot be used
        RosJob? job;
        try { job = Prepare(da, session); }
        catch (ArgumentException e)
        {
            AddRuntimeMessage(GH_RuntimeMessageLevel.Error, e.Message);
            return;
        }
        if (job is null) return;

        if (DependsOnScene) Watch(session);
        string key = $"{session.Profile.Name}#{session.Generation}{(DependsOnScene ? "s" + session.SceneVersion : "")}|{job.Key}";
        if (!slots.TryGetValue(da.Iteration, out var slot)) slots[da.Iteration] = slot = new Slot();
        if (slot.Key == key && slot.Done)
        {
            if (slot.Error is not null)
            {
                AddRuntimeMessage(GH_RuntimeMessageLevel.Error, Describe(slot.Error));
                Message = "failed";
                return;
            }
            Message = slot.Seconds < 10 ? $"{slot.Seconds * 1000:0} ms" : $"{slot.Seconds:0} s";
            Output(da, slot.Result!);   // may set its own Message
            return;
        }
        if (slot.Key != key) Start(da.Iteration, slot, key, job);
        Message = Working;
        AddRuntimeMessage(GH_RuntimeMessageLevel.Remark, $"Asking MoveIt ({Working})…");
    }

    protected override void AfterSolveInstance()
    {
        foreach (int stale in slots.Keys.Where(k => k >= iterations).ToArray())
        {
            slots[stale].Cts?.Cancel();
            slots.Remove(stale);
        }
        base.AfterSolveInstance();
    }

    void Start(int iteration, Slot slot, string key, RosJob job)
    {
        slot.Cts?.Cancel();
        var cts = new CancellationTokenSource();
        slot.Key = key;
        slot.Done = false;
        slot.Result = null;
        slot.Error = null;
        slot.Cts = cts;
        var watch = Stopwatch.StartNew();
        JobStarted?.Invoke(this, key);
        Task.Run(() => job.Work(cts.Token), cts.Token).ContinueWith(t =>
        {
            RhinoApp.InvokeOnUiThread((Action)(() =>
            {
                if (!slots.TryGetValue(iteration, out var s) || s != slot || s.Key != key || cts.IsCancellationRequested) return;
                s.Done = true;
                s.Seconds = watch.Elapsed.TotalSeconds;
                if (t.IsCompletedSuccessfully) s.Result = t.Result;
                else s.Error = t.Exception?.InnerException ?? new OperationCanceledException("cancelled");
                JobFinished?.Invoke(this, s.Seconds);
                Expire();
            }));
        }, TaskScheduler.Default);
    }

    void Expire()
    {
        if (expirePending) return;
        var doc = OnPingDocument();
        if (doc is null) return;
        expirePending = true;
        doc.ScheduleSolution(5, _ =>
        {
            expirePending = false;
            ExpireSolution(false);
        });
    }

    static string Describe(Exception e) => e switch
    {
        TimeoutException => "MoveIt did not answer in time: " + e.Message,
        RosException => e.Message,
        ArgumentException => e.Message,
        _ => $"{e.GetType().Name}: {e.Message}",
    };

    void CancelAll()
    {
        foreach (var s in slots.Values) s.Cts?.Cancel();
        slots.Clear();
        Watch(null);
    }

    public override void RemovedFromDocument(GH_Document document)
    {
        CancelAll();
        base.RemovedFromDocument(document);
    }

    public override void DocumentContextChanged(GH_Document document, GH_DocumentContext context)
    {
        if (context is GH_DocumentContext.Close or GH_DocumentContext.Unloaded) CancelAll();
        base.DocumentContextChanged(document, context);
    }
}
