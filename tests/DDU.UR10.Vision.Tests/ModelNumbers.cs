using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using DDU.UR10.Vision.Geometry;
using DDU.UR10.Vision.Imaging;
using DDU.UR10.Vision.Inference;
using DDU.UR10.Vision.Models;
using DDU.UR10.Vision.Perception;

namespace DDU.UR10.Vision.Tests;

/// <summary>
/// Every model of the list on one picture, on the processor, and a few numbers of each result. The numbers of a Windows
/// run are kept in Data/model_numbers.json; another system (macOS) has to find the same.
///   dotnet run -- numbers &lt;picture&gt; [--download] [--only &lt;step&gt;] [--write &lt;file&gt;]
/// --download gets missing models the way the plugin does; --write saves the numbers instead of comparing them.
/// The picture is COCO 000000000785 (a skier), which the repository does not hold.
/// </summary>
static class ModelNumbers
{
    sealed record Value(double Number, double Tolerance);

    static string KeptFile => Path.Combine(AppContext.BaseDirectory, "Data", "model_numbers.json");

    public static int Run(string[] args)
    {
        Console.WriteLine(OnnxHost.Status);
        if (!OnnxHost.Available) return 1;
        ModelRuntime.PreferGpu = false;
        var rgb = RgbImage.FromFile(args[0]);
        if (args.Contains("--download") && !Download()) return 1;
        string? Option(string name) => Array.IndexOf(args, name) is >= 0 and var i && i + 1 < args.Length ? args[i + 1] : null;
        string? only = Option("--only");

        var found = new SortedDictionary<string, Value>(StringComparer.Ordinal);
        void Set(string name, double number, double tolerance) => found[name] = new Value(Math.Round(number, 4), tolerance);
        object owner = new();
        string FileOf(string id, string file) => ModelStore.PathOf(ModelCatalog.Get(id), file);
        ModelSession Open(string id, string file) => ModelRuntime.Get(owner, id, file);
        void Step(string name, Action work, params string[] models)
        {
            if (only is not null && name != only) return;
            if (models.FirstOrDefault(m => !ModelStore.IsInstalled(ModelCatalog.Get(m))) is { } missing)
            {
                Console.WriteLine($"  {name}: {missing} is not installed");
                return;
            }
            ModelRuntime.Prepare(owner, models);
            var open = Stopwatch.StartNew();
            foreach (var m in models)
                foreach (var f in ModelCatalog.Get(m).Files.Where(f => f.Name.EndsWith(".onnx", StringComparison.Ordinal))) Open(m, f.Name);
            double opened = open.Elapsed.TotalSeconds;
            var run = Stopwatch.StartNew();
            work();
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"  {name}: opened in {opened:0.0} s, ran in {run.Elapsed.TotalSeconds:0.00} s"));
            ModelRuntime.Release(owner);
        }

        Step("objects", () =>
        {
            var d = ObjectDetector.Detect(Open("rfdetr-seg-small", "rfdetr-seg-small.onnx"), rgb, 0.5, FileOf("rfdetr-seg-small", "classes.json"))[0];
            var (x0, y0, x1, y1) = d.Box.Bounds();
            Set("objects class", d.ClassId, 0);
            Set("objects score", d.Score, 0.02);
            Set("objects left", x0, 3); Set("objects top", y0, 3); Set("objects right", x1, 3); Set("objects bottom", y1, 3);
            Set("objects mask", d.Mask!.Pixels().Count(), 0.03 * d.Mask.Pixels().Count());
        }, "rfdetr-seg-small");
        Step("text", () =>
        {
            var tokens = new ClipTokenizer(FileOf("owlv2-base", "vocab.json"), FileOf("owlv2-base", "merges.txt"));
            var d = TextDetector.Detect(Open("owlv2-base", "model_fp16.onnx"), tokens, rgb, ["a person", "a cup"], 0.1).OrderByDescending(x => x.Score).First();
            var (x0, y0, x1, y1) = d.Box.Bounds();
            Set("text class", d.ClassId, 0);
            Set("text score", d.Score, 0.04);
            Set("text left", x0, 5); Set("text top", y0, 5); Set("text right", x1, 5); Set("text bottom", y1, 5);
        }, "owlv2-base");
        Step("segment", () =>
        {
            var frame = new CameraFrame
            {
                Seq = 1, Jpeg = [], Width = rgb.Width, Height = rgb.Height, Arrived = 0, LagMs = 0, Sharpness = 0, HiRequest = 0, Device = "test",
            };
            var e = Segmenter.Encode(Open("sam21-small", "vision_encoder_fp16.onnx"), frame, rgb);
            var (mask, iou, _) = Segmenter.Segment(Open("sam21-small", "prompt_encoder_mask_decoder_fp16.onnx"), e, rgb.Width, rgb.Height,
                (0.43 * rgb.Width, 0.1 * rgb.Height, 0.78 * rgb.Width, 0.91 * rgb.Height), []);
            int area = mask!.Pixels().Count();
            Set("segment mask", area, 0.04 * area);
            Set("segment iou", iou, 0.04);
        }, "sam21-small");
        Step("body", () =>
        {
            var k = PoseEstimator.Run(Open("rtmpose-body-m", "end2end.onnx"), rgb, (0, 0, rgb.Width, rgb.Height), PoseEstimator.Body17);
            foreach (int i in new[] { 0, 9, 10, 15, 16 }) { Set($"body {i} x", k[i].X, 3); Set($"body {i} y", k[i].Y, 3); }
        }, "rtmpose-body-m");
        Step("hand", () =>
        {
            var k = PoseEstimator.Run(Open("rtmpose-hand-m", "end2end.onnx"), rgb, (0, 0, rgb.Width, rgb.Height), PoseEstimator.Hand21);
            Set("hand mean score", k.Average(p => p.Score), 0.03);
        }, "rtmpose-hand-m");
        Step("depth metric", () => Depth("depth metric", "da3-metric-large", true), "da3-metric-large");
        Step("depth", () => Depth("depth", "da3-base", false), "da3-base");
        Step("match", () =>
        {
            var turned = InferenceTests.Turned(rgb, 10, 25, -15);
            var extractor = Open("aliked-n16", "aliked-n16.onnx");
            var a = FeatureMatcher.Extract(extractor, rgb);
            var b = FeatureMatcher.Extract(extractor, turned);
            var pairs = FeatureMatcher.Match(Open("lightglue-aliked", "lightglue-aliked.onnx"), a, b);
            var s = FeatureMatcher.Similarity(pairs.Select(p => a.Points[p.A]).ToList(), pairs.Select(p => b.Points[p.B]).ToList(), 3);
            int agree = s.Inliers.Count(x => x);
            Set("match turn", s.Angle * 180 / Math.PI, 0.3);
            Set("match scale", s.Scale, 0.01);
            Set("match agree", agree, 0.1 * agree);
        }, "aliked-n16", "lightglue-aliked");

        void Depth(string name, string id, bool metric)
        {
            var d = DepthEstimator.Estimate(Open(id, "model_fp16.onnx"), rgb, CameraInfo.Guess(rgb.Width, rgb.Height), metric);
            var sorted = d.Metres.Where(v => v > 0 && float.IsFinite(v)).OrderBy(v => v).ToArray();
            foreach (int p in new[] { 10, 50, 90 })
            {
                double v = sorted[sorted.Length * p / 100];
                Set($"{name} {p} %", v, 0.03 * v);
            }
        }

        if (Option("--write") is { } file)
        {
            File.WriteAllText(file, JsonSerializer.Serialize(found, new JsonSerializerOptions { WriteIndented = true }) + "\n");
            Console.WriteLine($"{found.Count} numbers written to {file}");
            return 0;
        }
        var kept = JsonSerializer.Deserialize<Dictionary<string, Value>>(File.ReadAllText(KeptFile))!;
        int wrong = 0, compared = 0;
        foreach (var (name, want) in kept)
        {
            if (only is not null && !name.StartsWith(only + " ", StringComparison.Ordinal)) continue;
            bool ok = found.TryGetValue(name, out var v) && Math.Abs(v.Number - want.Number) <= want.Tolerance;
            compared++;
            if (!ok) wrong++;
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"  {(ok ? "same" : "DIFFERENT")}  {name}: {v?.Number.ToString(CultureInfo.InvariantCulture) ?? "missing"} (Windows {want.Number}, tolerance {want.Tolerance:0.###})"));
        }
        Console.WriteLine($"{compared - wrong} of {compared} numbers as on Windows");
        return wrong == 0 && compared > 0 ? 0 : 1;
    }

    /// <summary>All missing models, with the plugin's own downloader.</summary>
    static bool Download()
    {
        var clock = Stopwatch.StartNew();
        var missing = ModelCatalog.All.Where(m => !ModelStore.IsInstalled(m)).ToList();
        foreach (var m in missing) ModelDownloads.Start(m);
        while (missing.Any(m => ModelDownloads.IsRunning(m.Id))) Thread.Sleep(500);
        foreach (var m in missing) Console.WriteLine($"  {m.Id}: {ModelDownloads.StateOf(m.Id)?.Text}");
        Console.WriteLine($"  downloaded and checked in {clock.Elapsed.TotalSeconds:0} s to {ModelStore.Root}");
        return missing.All(ModelStore.IsInstalled);
    }
}
