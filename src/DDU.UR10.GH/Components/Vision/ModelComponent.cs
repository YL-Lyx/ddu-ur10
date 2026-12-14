using System.Drawing;
using System.Windows.Forms;
using DDU.UR10.Vision;
using DDU.UR10.Vision.Inference;
using DDU.UR10.Vision.Models;
using Grasshopper.GUI;
using Grasshopper.GUI.Canvas;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Attributes;
using Rhino;

namespace DDU.UR10.GH.Components.Vision;

/// <summary>
/// Base of the components that run a model. A model runs in the background so Grasshopper stays usable; while it runs
/// the outputs keep the last result and the message bar says "Working". It recomputes only when its inputs change
/// (the key). A missing model turns the component orange with a Get model button on its face.
/// </summary>
public abstract class ModelComponent : GH_Component
{
    sealed class Slot
    {
        public string? Key;
        public object? Result;
        public Exception? Error;
        public bool Running;
        public CancellationTokenSource? Cancel;
        public TimeSpan Took;
    }

    readonly Dictionary<int, Slot> _slots = new();
    readonly object _gate = new();

    /// <summary>The model to get, when one is missing (shown on the face).</summary>
    internal ModelInfo? Needed { get; private set; }

    protected ModelComponent(string name, string nickname, string description, string subcategory)
        : base(name, nickname, description, DDU_UR10Info.Tab, subcategory)
    {
        ModelDownloads.Changed += OnModelChanged;
    }

    public override void CreateAttributes() => m_attributes = new ModelAttributes(this);

    protected override void BeforeSolveInstance()
    {
        Needed = null;
        base.BeforeSolveInstance();
    }

    protected override void AfterSolveInstance()
    {
        base.AfterSolveInstance();
        int iterations = RunCount;
        lock (_gate)
            foreach (var k in _slots.Keys.Where(k => k >= iterations).ToList())
            {
                _slots[k].Cancel?.Cancel();
                _slots.Remove(k);
            }
        if (Needed is not null) Message = "Needs model";
        Attributes?.ExpireLayout();
    }

    /// <summary>
    /// Returns the result for this iteration's <paramref name="key"/>: true with the result when it is ready; false while
    /// it is being computed (then <paramref name="result"/> is the previous result, or default) or when a model is missing.
    /// </summary>
    protected bool Compute<T>(IGH_DataAccess da, string key, IEnumerable<string> models, Func<CancellationToken, T> work, out T? result)
    {
        result = default;
        foreach (var id in models)
        {
            try { ModelRuntime.Require(id); }
            catch (ModelUnavailableException e)
            {
                Needed ??= e.Model;
                AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, e.Message);
                return false;
            }
        }
        Slot slot;
        lock (_gate)
        {
            if (!_slots.TryGetValue(da.Iteration, out slot!)) _slots[da.Iteration] = slot = new Slot();
            if (slot.Key == key && !slot.Running)
            {
                if (slot.Error is not null)
                {
                    Report(slot.Error);
                    return false;
                }
                result = (T?)slot.Result;
                Message = slot.Took.TotalSeconds >= 1 ? $"{slot.Took.TotalSeconds:0.0} s" : $"{slot.Took.TotalMilliseconds:0} ms";
                return true;
            }
            result = slot.Result is T previous ? previous : default;
            Message = "Working";
            if (slot.Key == key && slot.Running) return false;
            slot.Cancel?.Cancel();
            var cts = new CancellationTokenSource();
            slot.Key = key;
            slot.Running = true;
            slot.Error = null;
            slot.Cancel = cts;
            var started = DateTime.UtcNow;
            int iteration = da.Iteration;
            Task.Run(() =>
            {
                object? r = null;
                Exception? error = null;
                try { r = work(cts.Token); }
                catch (Exception e) { error = e; }
                lock (_gate)
                {
                    if (!_slots.TryGetValue(iteration, out var s) || s.Key != key || s.Cancel != cts) return;
                    s.Running = false;
                    s.Took = DateTime.UtcNow - started;
                    if (error is null) s.Result = r;
                    s.Error = error is OperationCanceledException ? null : error;
                }
                ScheduleExpire();
            });
        }
        return false;
    }

    void Report(Exception e)
    {
        var root = e is AggregateException a ? a.GetBaseException() : e;
        if (root is ModelUnavailableException mu)
        {
            Needed ??= mu.Model;
            AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, mu.Message);
        }
        else if (ModelRuntime.IsOutOfMemory(root))
            AddRuntimeMessage(GH_RuntimeMessageLevel.Error, "Not enough GPU memory. Close other models or programs, or turn off Use the GPU in the menu.");
        else
        {
            AddRuntimeMessage(GH_RuntimeMessageLevel.Error, root.Message);
            VisionLog.Write($"{Name}: {root}");
        }
        Message = "Failed";
    }

    /// <summary>Recomputes from scratch (drops cached results), e.g. after a menu setting changed.</summary>
    protected void Recompute()
    {
        lock (_gate)
        {
            foreach (var s in _slots.Values) s.Cancel?.Cancel();
            _slots.Clear();
        }
        ExpireSolution(true);
    }

    void ScheduleExpire()
    {
        RhinoApp.InvokeOnUiThread((Action)(() =>
        {
            var doc = OnPingDocument();
            if (doc is null) return;
            doc.ScheduleSolution(5, _ => ExpireSolution(false));
        }));
    }

    void OnModelChanged(string id)
    {
        var needed = Needed;
        if (needed is null || needed.Id != id) return;
        RhinoApp.InvokeOnUiThread((Action)(() =>
        {
            if (ModelStore.IsInstalled(needed)) ExpireSolution(true);
            else Grasshopper.Instances.ActiveCanvas?.Invalidate();
        }));
    }

    protected override void AppendAdditionalComponentMenuItems(ToolStripDropDown menu)
    {
        base.AppendAdditionalComponentMenuItems(menu);
        Menu_AppendSeparator(menu);
        Menu_AppendItem(menu, "Models...", (_, _) => ModelWindow.Open(Needed?.Id));
        Menu_AppendItem(menu, "Use the GPU", (_, _) =>
        {
            ModelRuntime.PreferGpu = !ModelRuntime.PreferGpu;
            foreach (var m in ModelCatalog.All) ModelRuntime.Unload(m.Id);
            Recompute();
        }, true, ModelRuntime.PreferGpu);
    }

    public override void RemovedFromDocument(GH_Document document)
    {
        ModelDownloads.Changed -= OnModelChanged;
        lock (_gate) foreach (var s in _slots.Values) s.Cancel?.Cancel();
        ModelRuntime.Release(this);
        base.RemovedFromDocument(document);
    }

    public override void DocumentContextChanged(GH_Document document, GH_DocumentContext context)
    {
        if (context == GH_DocumentContext.Unloaded || context == GH_DocumentContext.Close) ModelRuntime.Release(this);
        base.DocumentContextChanged(document, context);
    }

    /// <summary>"DirectML" or "CPU" for the status text, from the sessions this component opened.</summary>
    protected static string Where(ModelSession s) => s.OnGpu ? "GPU" : s.Provider;
}

/// <summary>Adds a "Get model" strip under the component while its model is missing, with the download progress.</summary>
internal sealed class ModelAttributes(ModelComponent owner) : GH_ComponentAttributes(owner)
{
    const int Strip = 22;
    RectangleF _button;

    new ModelComponent Owner => (ModelComponent)base.Owner;

    protected override void Layout()
    {
        base.Layout();
        if (Owner.Needed is null) { _button = RectangleF.Empty; return; }
        var b = Bounds;
        _button = new RectangleF(b.X + 2, b.Bottom + 2, Math.Max(b.Width - 4, 90), Strip - 4);
        Bounds = new RectangleF(b.X, b.Y, Math.Max(b.Width, _button.Width + 4), b.Height + Strip);
    }

    protected override void Render(GH_Canvas canvas, Graphics graphics, GH_CanvasChannel channel)
    {
        base.Render(canvas, graphics, channel);
        if (channel != GH_CanvasChannel.Objects || _button.IsEmpty || Owner.Needed is not { } m) return;
        var job = ModelDownloads.StateOf(m.Id);
        using var back = new SolidBrush(Color.FromArgb(255, 200, 120));
        graphics.FillRectangle(back, _button);
        if (job is { Running: true })
        {
            using var bar = new SolidBrush(Color.FromArgb(120, 190, 90));
            graphics.FillRectangle(bar, _button.X, _button.Y, _button.Width * (float)job.Fraction, _button.Height);
        }
        using var pen = new Pen(Color.FromArgb(120, 80, 20));
        graphics.DrawRectangle(pen, _button.X, _button.Y, _button.Width, _button.Height);
        string text = job is { Running: true } ? $"Downloading {job.Fraction:P0}" : $"Get model ({ModelCatalog.FormatSize(m.Size)})";
        using var font = new Font(GH_FontServer.Standard.FontFamily, 7f, FontStyle.Bold);
        var format = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
        graphics.DrawString(text, font, Brushes.Black, _button, format);
    }

    public override GH_ObjectResponse RespondToMouseDown(GH_Canvas sender, GH_CanvasMouseEvent e)
    {
        if (e.Button == MouseButtons.Left && !_button.IsEmpty && _button.Contains(e.CanvasLocation) && Owner.Needed is { } m)
        {
            ModelWindow.Open(m.Id);
            return GH_ObjectResponse.Handled;
        }
        return base.RespondToMouseDown(sender, e);
    }
}
