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
/// Base of the components that run a model. A model runs in the background so Grasshopper stays usable. It recomputes
/// only when its inputs change (the key). With a live camera the key changes with every picture: a running job is never
/// cancelled for a newer picture; when it finishes, its result is shown and the newest picture that arrived meanwhile
/// is computed next (pictures in between are skipped). So results keep coming at the speed of the model, and the
/// outputs always hold the latest result. A missing model turns the component orange with a Get model button on its
/// face; the result picture (Preview) is drawn on the face.
/// </summary>
public abstract class ModelComponent : GH_Component
{
    sealed class Slot
    {
        public string? Key;             // key of Result
        public object? Result;
        public Exception? Error;
        public TimeSpan Took;
        public string? RunningKey;      // key being computed, null when idle
        public string? PendingKey;      // newest key that arrived while busy
        public Func<CancellationToken, object?>? PendingWork;
        public CancellationTokenSource? Cancel;
        public long LastDone;           // Stopwatch ticks of the last result
        public double Interval;         // seconds between results, smoothed
    }

    readonly Dictionary<int, Slot> _slots = new();
    readonly object _gate = new();
    Bitmap? _face;
    Bitmap? _faceSource;
    long _finished;
    double _lastMs;

    /// <summary>Jobs finished since the component was created (for status and tests).</summary>
    public long Finished => Interlocked.Read(ref _finished);

    /// <summary>Time of the last finished job in milliseconds.</summary>
    public double LastMilliseconds => Volatile.Read(ref _lastMs);

    /// <summary>The model to get, when one is missing (shown on the face).</summary>
    internal ModelInfo? Needed { get; private set; }

    /// <summary>The picture drawn on the face (the last Preview), or null.</summary>
    internal Bitmap? FacePicture => _face;

    /// <summary>Draw the Preview on the component (menu; saved with the document).</summary>
    internal bool ShowFace { get; set; } = true;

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

    /// <summary>Shows <paramref name="picture"/> on the component face (call with the bitmap given to the Preview output).
    /// The face shows a small copy, so the canvas does not scale the full picture down at every paint; for pictures in
    /// a job's result the copy is made in the background (<see cref="Launch"/>), otherwise here.</summary>
    protected void Face(Bitmap? picture)
    {
        if (picture is null || ReferenceEquals(picture, _faceSource)) return;
        _faceSource = picture;
        if (!Thumbs.TryGetValue(picture, out var thumb))
        {
            thumb = Thumb(picture);
            if (thumb is null) return;
        }
        _face = thumb;   // not disposed when replaced: the garbage collector frees it with the result it belongs to
    }

    static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Bitmap, Bitmap> Thumbs = new();

    static Bitmap? Thumb(Bitmap picture)
    {
        try
        {
            float scale = Math.Min(1f, Math.Min(ModelAttributes.PictureWidth * 1.5f / picture.Width, ModelAttributes.PictureHeight * 1.5f / picture.Height));
            int w = Math.Max(1, (int)(picture.Width * scale)), h = Math.Max(1, (int)(picture.Height * scale));
            var thumb = new Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
            using var g = Graphics.FromImage(thumb);
            g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBilinear;
            g.DrawImage(picture, 0, 0, w, h);
            return thumb;
        }
        catch (ArgumentException) { return null; }   // the picture was disposed meanwhile
    }

    /// <summary>Background thread, before the result is shown: small copies of the pictures in it, for the face.</summary>
    static void MakeThumbs(object? result)
    {
        if (result is not System.Runtime.CompilerServices.ITuple t) return;
        for (int i = 0; i < t.Length; i++)
            if (t[i] is Bitmap b && !Thumbs.TryGetValue(b, out _) && Thumb(b) is { } thumb)
                Thumbs.AddOrUpdate(b, thumb);
    }

    /// <summary>
    /// Returns the result for this iteration's <paramref name="key"/>: true with the result when it is ready; false while
    /// it is being computed (then <paramref name="result"/> is the latest result for an earlier key, or default) or when a
    /// model is missing.
    /// </summary>
    protected bool Compute<T>(IGH_DataAccess da, string key, IEnumerable<string> models, Func<CancellationToken, T> work, out T? result)
    {
        result = default;
        var ids = models.ToList();
        foreach (var id in ids)
        {
            try { ModelRuntime.Require(id); }
            catch (ModelUnavailableException e)
            {
                Needed ??= e.Model;
                AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, e.Message);
                return false;
            }
        }
        ModelRuntime.Prepare(this, ids);
        Slot slot;
        lock (_gate)
        {
            if (!_slots.TryGetValue(da.Iteration, out slot!)) _slots[da.Iteration] = slot = new Slot();
            if (slot.Key == key && slot.RunningKey != key)
            {
                if (slot.Error is not null)
                {
                    Report(slot.Error);
                    return false;
                }
                result = (T?)slot.Result;
                Message = Timing(slot);
                return true;
            }
            result = slot.Result is T previous ? previous : default;
            Message = ids.Any(ModelRuntime.IsOpening) ? "Loading model" : slot.Result is null ? "Working" : Timing(slot);
            if (slot.RunningKey == key) return false;
            object? Boxed(CancellationToken c) => work(c);
            if (slot.RunningKey is not null)
            {
                slot.PendingKey = key;          // replaces any older waiting picture
                slot.PendingWork = Boxed;
                return false;
            }
            slot.Cancel ??= new CancellationTokenSource();
            Launch(da.Iteration, slot, key, Boxed);
        }
        return false;
    }

    /// <summary>Starts one job; called under <see cref="_gate"/>.</summary>
    void Launch(int iteration, Slot slot, string key, Func<CancellationToken, object?> work)
    {
        slot.RunningKey = key;
        var cts = slot.Cancel!;
        var started = System.Diagnostics.Stopwatch.StartNew();
        Task.Run(() =>
        {
            object? r = null;
            Exception? error = null;
            try
            {
                r = work(cts.Token);
                MakeThumbs(r);
            }
            catch (Exception e) { error = e; }
            lock (_gate)
            {
                if (!_slots.TryGetValue(iteration, out var s) || s != slot || cts.IsCancellationRequested) return;
                long now = System.Diagnostics.Stopwatch.GetTimestamp();
                if (s.LastDone != 0)
                {
                    double gap = (now - s.LastDone) / (double)System.Diagnostics.Stopwatch.Frequency;
                    s.Interval = s.Interval == 0 ? gap : 0.7 * s.Interval + 0.3 * gap;
                }
                s.LastDone = now;
                s.RunningKey = null;
                Interlocked.Increment(ref _finished);
                Volatile.Write(ref _lastMs, started.Elapsed.TotalMilliseconds);
                if (error is OperationCanceledException) { }
                else
                {
                    s.Key = key;
                    s.Took = started.Elapsed;
                    s.Error = error;
                    if (error is null) s.Result = r;
                }
                if (s.PendingKey is { } next && s.PendingWork is { } nextWork)
                {
                    s.PendingKey = null;
                    s.PendingWork = null;
                    Launch(iteration, s, next, nextWork);
                }
            }
            ScheduleExpire();
        });
    }

    static string Timing(Slot s)
    {
        string t = s.Took.TotalSeconds >= 1 ? $"{s.Took.TotalSeconds:0.0} s" : $"{s.Took.TotalMilliseconds:0} ms";
        bool live = s.Interval > 0 && (System.Diagnostics.Stopwatch.GetTimestamp() - s.LastDone) < 3 * System.Diagnostics.Stopwatch.Frequency;
        return live ? $"{t} · {1 / s.Interval:0.0}/s" : t;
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
            AddRuntimeMessage(GH_RuntimeMessageLevel.Error, OperatingSystem.IsWindows()
                ? "Not enough GPU memory. Close other models or programs, or turn off Use the GPU in the menu."
                : "Not enough memory. Close other models or programs.");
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
        _face = null;
        _faceSource = null;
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
        Menu_AppendItem(menu, "Show picture", (_, _) =>
        {
            ShowFace = !ShowFace;
            Attributes?.ExpireLayout();
            Grasshopper.Instances.ActiveCanvas?.Invalidate();
        }, true, ShowFace);
        if (!UsesModels) return;
        Menu_AppendItem(menu, "Models...", (_, _) => ModelWindow.Open(Needed?.Id));
        if (!OperatingSystem.IsWindows()) return;   // a Mac runs the models on the processor only
        Menu_AppendItem(menu, "Use the GPU", (_, _) =>
        {
            ModelRuntime.PreferGpu = !ModelRuntime.PreferGpu;
            foreach (var m in ModelCatalog.All) ModelRuntime.Unload(m.Id);
            Recompute();
        }, true, ModelRuntime.PreferGpu);
    }

    /// <summary>False for components that run in the background without a model (the calibration): no model menu items.</summary>
    protected virtual bool UsesModels => true;

    public override bool Write(GH_IO.Serialization.GH_IWriter writer)
    {
        writer.SetBoolean("ShowFace", ShowFace);
        return base.Write(writer);
    }

    public override bool Read(GH_IO.Serialization.GH_IReader reader)
    {
        if (reader.ItemExists("ShowFace")) ShowFace = reader.GetBoolean("ShowFace");
        return base.Read(reader);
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

/// <summary>
/// Under the component: a "Get model" strip while its model is missing (with the download progress), and the result
/// picture (the last Preview) so results are visible without an image viewer.
/// </summary>
internal sealed class ModelAttributes(ModelComponent owner) : GH_ComponentAttributes(owner)
{
    const int Strip = 22;
    internal const int PictureWidth = 200;
    internal const int PictureHeight = 240;
    RectangleF _button;
    RectangleF _picture;

    new ModelComponent Owner => (ModelComponent)base.Owner;

    protected override void Layout()
    {
        // As GH_ComponentAttributes.Layout, but widened to the picture before the parameters are placed: widening
        // afterwards left the output grips inside the component, where no wire could start from them.
        Pivot = GH_Convert.ToPoint(Pivot);
        var box = LayoutComponentBox(Owner);
        LayoutInputParams(Owner, box);
        LayoutOutputParams(Owner, box);
        var b = LayoutBounds(Owner, box);
        if (b.Width < PictureWidth)
        {
            box = new RectangleF(box.X, box.Y, box.Width + PictureWidth - b.Width, box.Height);
            LayoutInputParams(Owner, box);
            LayoutOutputParams(Owner, box);
            b = LayoutBounds(Owner, box);
        }
        m_innerBounds = box;
        Bounds = b;
        float width = Math.Max(b.Width, PictureWidth);
        float bottom = b.Bottom;
        _button = RectangleF.Empty;
        _picture = RectangleF.Empty;
        if (Owner.Needed is not null)
        {
            _button = new RectangleF(b.X + 2, bottom + 2, Math.Max(width - 4, 90), Strip - 4);
            bottom += Strip;
        }
        if (Owner.ShowFace && Owner.FacePicture is not null)
        {
            _picture = new RectangleF(b.X, bottom + 2, width, PictureHeight);
            bottom = _picture.Bottom;
        }
        Bounds = new RectangleF(b.X, b.Y, Math.Max(b.Width, width), bottom - b.Y);
    }

    protected override void Render(GH_Canvas canvas, Graphics graphics, GH_CanvasChannel channel)
    {
        base.Render(canvas, graphics, channel);
        if (channel != GH_CanvasChannel.Objects) return;
        if (!_picture.IsEmpty && Owner.FacePicture is { } face) DrawPicture(graphics, face, _picture);
        if (_button.IsEmpty || Owner.Needed is not { } m) return;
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

    static void DrawPicture(Graphics g, Bitmap picture, RectangleF r)
    {
        using var background = new SolidBrush(Color.FromArgb(30, 30, 30));
        using var border = new Pen(Color.FromArgb(90, 0, 0, 0));
        g.FillRectangle(background, r);
        try
        {
            float scale = Math.Min((r.Width - 4) / picture.Width, (r.Height - 4) / picture.Height);
            float w = picture.Width * scale, h = picture.Height * scale;
            var mode = g.InterpolationMode;
            g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.Bilinear;
            g.DrawImage(picture, r.X + (r.Width - w) / 2, r.Y + (r.Height - h) / 2, w, h);
            g.InterpolationMode = mode;
        }
        catch (ArgumentException) { }   // the bitmap was disposed by a newer result
        g.DrawRectangle(border, r.X, r.Y, r.Width, r.Height);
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
