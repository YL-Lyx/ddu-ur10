using System.Diagnostics;
using DDU.UR10.Vision;
using DDU.UR10.Vision.Geometry;
using DDU.UR10.Vision.Imaging;
using DDU.UR10.Vision.Inference;
using DDU.UR10.Vision.Models;
using DDU.UR10.Vision.Perception;

namespace DDU.UR10.Vision.Tests;

/// <summary>
/// Live load outside Rhino: every model runs in its own loop at the same time, each on a fresh picture per run, as the
/// model components do on a live camera. Prints per model the runs, median time and runs per second, and the CPU load.
///   dotnet run -- livebench [seconds] [rfdetr owlv2 sam pose depth depthbase]
/// </summary>
internal static class LiveBench
{
    /// <summary>Time of each step around RF-DETR: decode, resize and normalise, model, post-processing.</summary>
    public static int Steps()
    {
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var jpeg = File.ReadAllBytes(Path.Combine(home, ".phone_vision", "grasp", "reference.jpg"));
        string classes = ModelStore.PathOf(ModelCatalog.Find("rfdetr-seg-small")!, "classes.json");
        var s = ModelRuntime.Get(Owner, "rfdetr-seg-small", "rfdetr-seg-small.onnx");
        int size = (int)s.Inputs[0].Shape[3];
        var t = new Dictionary<string, List<double>>();
        void T(string k, Action a) { var sw = Stopwatch.StartNew(); a(); (t.TryGetValue(k, out var l) ? l : t[k] = []).Add(sw.Elapsed.TotalMilliseconds); }
        for (int i = 0; i < 30; i++)
        {
            RgbImage rgb = null!; RgbImage small = null!; float[] chw = null!;
            T("decode", () => rgb = RgbImage.FromJpeg(jpeg));
            T("resize", () => small = rgb.Resize(size, size));
            T("normalise", () => chw = small.ToChw([0.485f, 0.456f, 0.406f], [0.229f, 0.224f, 0.225f]));
            T("model", () => s.Run([new Tensor(s.Inputs[0].Name, chw, [1, 3, size, size])], null));
            T("detect total", () => ObjectDetector.Detect(s, rgb, 0.4, classes));
            T("detect no masks", () => ObjectDetector.Detect(s, rgb, 0.4, classes, masks: false));
        }
        {
            var rgb = RgbImage.FromJpeg(jpeg);
            var small = rgb.Resize(size, size).ToChw([0.485f, 0.456f, 0.406f], [0.229f, 0.224f, 0.225f]);
            var r = s.Run([new Tensor(s.Inputs[0].Name, small, [1, 3, size, size])], null);
            foreach (var (k, v) in r) Console.WriteLine($"  output {k} [{string.Join(",", v.Shape)}]");
            var found = ObjectDetector.Detect(s, rgb, 0.4, classes);
            foreach (var d in found) Console.WriteLine($"  {d.Class} {d.Score:0.00} box {d.Box.Width:0}x{d.Box.Height:0} mask {d.Mask?.Width}x{d.Mask?.Height}");
            var m = r["masks"];
            int mh = (int)m.Shape[2], mw = (int)m.Shape[3];
            var map = m.Floats.AsSpan(0, mh * mw).ToArray();
            T("frommap full", () => Mask2D.FromMap(map, mw, mh, rgb.Width, rgb.Height, 0f));
            var full = Mask2D.FromMap(map, mw, mh, rgb.Width, rgb.Height, -1e9f)!;
            T("largest full", () => full.LargestRegion());
            T("copy masks", () => m.Floats.AsSpan().ToArray());
        }
        Console.WriteLine($"picture {RgbImage.FromJpeg(jpeg).Width}x{RgbImage.FromJpeg(jpeg).Height}, input {size}");
        foreach (var (k, l) in t) Console.WriteLine($"  {k,-16} median {l.OrderBy(x => x).ElementAt(l.Count / 2),6:0.0} ms");
        return 0;
    }

    public static int Run(string[] args)
    {
        double seconds = args.Length > 0 && double.TryParse(args[0], out var s) ? s : 30;
        var only = args.Skip(1).ToHashSet(StringComparer.OrdinalIgnoreCase);
        bool Want(string n) => only.Count == 0 || only.Contains(n);
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var jpegs = new[] { Path.Combine(home, ".phone_vision", "grasp", "reference.jpg"), Path.Combine(home, ".phone_vision", "grasp", "look.jpg") }
            .Where(File.Exists).Select(File.ReadAllBytes).ToArray();
        if (jpegs.Length == 0) { Console.WriteLine("no pictures in ~/.phone_vision/grasp"); return 1; }
        long seq = 0;
        CameraFrame NewFrame()
        {
            long n = Interlocked.Increment(ref seq);
            var jpeg = jpegs[n % jpegs.Length];
            var rgb = RgbImage.FromJpeg(jpeg);
            return new CameraFrame
            {
                Seq = n, Jpeg = jpeg, Width = rgb.Width, Height = rgb.Height, Arrived = Stopwatch.GetTimestamp(), LagMs = 0,
                Sharpness = 0, HiRequest = 0, Device = "bench",
            };
        }
        object owner = new();
        string Text(string id, string file) => File.ReadAllText(ModelStore.PathOf(ModelCatalog.Find(id)!, file));

        var loops = new List<(string Name, Func<CameraFrame, RgbImage, object?> Work)>();
        if (Want("rfdetr"))
        {
            string classes = ModelStore.PathOf(ModelCatalog.Find("rfdetr-seg-small")!, "classes.json");
            loops.Add(("rfdetr", (f, rgb) => ObjectDetector.Detect(ModelRuntime.Get(owner, "rfdetr-seg-small", "rfdetr-seg-small.onnx"), rgb, 0.4, classes)));
        }
        if (Want("owlv2"))
        {
            var owl = ModelCatalog.Find("owlv2-base")!;
            var tok = new ClipTokenizer(ModelStore.PathOf(owl, "vocab.json"), ModelStore.PathOf(owl, "merges.txt"));
            loops.Add(("owlv2", (f, rgb) => TextDetector.Detect(ModelRuntime.Get(owner, "owlv2-base", "model_fp16.onnx"), tok, rgb, ["wooden block"], 0.02)));
        }
        if (Want("sam"))
            loops.Add(("sam", (f, rgb) =>
            {
                var emb = Segmenter.Encode(ModelRuntime.Get(owner, "sam21-small", "vision_encoder_fp16.onnx"), f, rgb);
                return Segmenter.Segment(ModelRuntime.Get(owner, "sam21-small", "prompt_encoder_mask_decoder_fp16.onnx"), emb, rgb.Width, rgb.Height,
                    (152, 545, 322, 645), []);
            }));
        if (Want("pose"))
            loops.Add(("pose", (f, rgb) =>
            {
                var body = PoseEstimator.Run(ModelRuntime.Get(owner, "rtmpose-body-m", "end2end.onnx"), rgb, (0, 0, rgb.Width, rgb.Height), PoseEstimator.Body17);
                return PoseEstimator.Run(ModelRuntime.Get(owner, "rtmpose-hand-m", "end2end.onnx"), rgb, (0, 0, rgb.Width / 2.0, rgb.Height / 2.0), PoseEstimator.Hand21);
            }));
        if (Want("depth"))
            loops.Add(("depth", (f, rgb) => DepthEstimator.Estimate(ModelRuntime.Get(owner, "da3-metric-large", "model_fp16.onnx"), rgb, CameraInfo.GingerPhone, metric: true,
                tiled: Environment.GetEnvironmentVariable("DDU_DEPTH_TILED") == "1")));
        if (Want("depthbase"))
            loops.Add(("depthbase", (f, rgb) => DepthEstimator.Estimate(ModelRuntime.Get(owner, "da3-base", "model_fp16.onnx"), rgb, CameraInfo.GingerPhone, metric: false)));

        // Open everything first (one at a time, as in Rhino), so the loops measure runs only.
        var open = Stopwatch.StartNew();
        foreach (var id in new[] { "rfdetr-seg-small", "owlv2-base", "sam21-small", "rtmpose-body-m", "rtmpose-hand-m", "da3-metric-large", "da3-base" })
            if (loops.Any(l => id.StartsWith(l.Name[..Math.Min(3, l.Name.Length)], StringComparison.Ordinal) || (l.Name.StartsWith("pose") && id.StartsWith("rtm")) ||
                               (l.Name == "depth" && id == "da3-metric-large") || (l.Name == "depthbase" && id == "da3-base")))
                ModelRuntime.Prepare(owner, [id]);
        foreach (var (name, work) in loops)
        {
            var f = NewFrame();
            work(f, RgbImage.Of(f));   // first run: opens (waits for the queue) and warms up
        }
        Console.WriteLine($"opened and warmed up in {open.Elapsed.TotalSeconds:0.0} s:");
        foreach (var (k, v) in ModelRuntime.OpenTime().OrderBy(kv => kv.Key)) Console.WriteLine($"  {k}: {v.TotalSeconds:0.00} s");
        foreach (var (k, p) in ModelRuntime.Open()) Console.WriteLine($"  {k} on {p}");

        var sessions = ModelRuntime.Open().Select(o => o.Key).ToList();
        var before = sessions.ToDictionary(k => k, k => Session(k).RunSeconds);
        var proc = Process.GetCurrentProcess();
        var cpu0 = proc.TotalProcessorTime;
        var wall = Stopwatch.StartNew();
        var results = loops.Select(l => (l.Name, Times: new List<double>())).ToList();
        var tasks = loops.Select((l, i) => Task.Run(() =>
        {
            while (wall.Elapsed.TotalSeconds < seconds)
            {
                var f = NewFrame();
                var sw = Stopwatch.StartNew();
                l.Work(f, RgbImage.Of(f));
                results[i].Times.Add(sw.Elapsed.TotalMilliseconds);
            }
        })).ToArray();
        Task.WaitAll(tasks);
        double secs = wall.Elapsed.TotalSeconds;
        proc.Refresh();
        double cpu = (proc.TotalProcessorTime - cpu0).TotalSeconds / secs / Environment.ProcessorCount * 100;
        Console.WriteLine($"all {loops.Count} loops at once for {secs:0} s, CPU {cpu:0} % of {Environment.ProcessorCount} logical processors:");
        foreach (var (name, times) in results)
        {
            var t = times.OrderBy(x => x).ToList();
            Console.WriteLine($"  {name,-10} {t.Count,4} runs  {t.Count / secs,5:0.0}/s  median {t[t.Count / 2],6:0} ms  p90 {t[(int)(t.Count * 0.9)],6:0} ms");
        }
        Console.WriteLine("time inside the model runs (model plus copying in and out), per loop iteration:");
        foreach (var k in sessions)
        {
            var n = results.FirstOrDefault(r => Owns(r.Name, k));
            if (n.Times is null || n.Times.Count == 0) continue;
            Console.WriteLine($"  {k,-50} {(Session(k).RunSeconds - before[k]) * 1000 / n.Times.Count,6:0} ms");
        }
        return 0;
    }

    static ModelSession Session(string key)
    {
        int slash = key.IndexOf('/');
        return ModelRuntime.Get(Owner, key[..slash], key[(slash + 1)..]);
    }

    static readonly object Owner = new();

    static bool Owns(string loop, string key) => loop switch
    {
        "rfdetr" => key.StartsWith("rfdetr"),
        "owlv2" => key.StartsWith("owlv2"),
        "sam" => key.StartsWith("sam21"),
        "pose" => key.StartsWith("rtmpose"),
        "depth" => key.StartsWith("da3-metric"),
        "depthbase" => key.StartsWith("da3-base"),
        _ => false,
    };
}
