using System.Drawing;
using System.Globalization;
using System.Runtime.CompilerServices;
using DDU.UR10.Vision;
using DDU.UR10.Vision.Imaging;
using DDU.UR10.Vision.Inference;
using DDU.UR10.Vision.Models;
using DDU.UR10.Vision.Perception;
using Grasshopper.Kernel;
using Rhino.Geometry;

namespace DDU.UR10.GH.Components.Vision;

/// <summary>Model ids and file names, as in the plugin's model list (catalog.json).</summary>
internal static class Models
{
    public const string Owl = "owlv2-base";
    public const string Sam = "sam21-small";
    public const string DepthMetric = "da3-metric-large";
    public const string DepthBase = "da3-base";
    public const string Body = "rtmpose-body-m";
    public const string Hand = "rtmpose-hand-m";
    public const string RfDetr = "rfdetr-seg-small";
    public const string Aliked = "aliked-n16";
    public const string LightGlue = "lightglue-aliked";

    static readonly Dictionary<string, ClipTokenizer> Tokenizers = new();

    public static ClipTokenizer Tokenizer()
    {
        var m = ModelRuntime.Require(Owl);
        string vocab = ModelStore.PathOf(m, "vocab.json");
        lock (Tokenizers)
        {
            if (!Tokenizers.TryGetValue(vocab, out var t))
                Tokenizers[vocab] = t = new ClipTokenizer(vocab, ModelStore.PathOf(m, "merges.txt"));
            return t;
        }
    }

    /// <summary>A key that changes when the picture changes.</summary>
    public static string KeyOf(CameraImage image) => $"{image.Frame.Seq}:{RuntimeHelpers.GetHashCode(image.Frame)}";

    public static string KeyOf(IEnumerable<Detection2D> detections) =>
        string.Join(";", detections.Select(d => string.Create(CultureInfo.InvariantCulture,
            $"{d.Class}:{d.Box.Cx:0.0},{d.Box.Cy:0.0},{d.Box.Width:0.0},{d.Box.Height:0.0},{(d.Image is null ? "" : KeyOf(d.Image))}")));

    public static IEnumerable<Detection2D> Detections2D(IEnumerable<object> raw) =>
        raw.Select(Geo.Unwrap<Detection2D>).Where(d => d is not null).Cast<Detection2D>();
}

/// <summary>Detect Objects: boxes of objects; RF-DETR without a prompt, OWLv2 with a text prompt.</summary>
public sealed class DetectObjectsComponent : ModelComponent
{
    public DetectObjectsComponent()
        : base("Detect Objects", "Detect",
            "Object detection. Without a Prompt: RF-DETR Seg (the 80 COCO classes, fast, with masks). With a Prompt: OWLv2 " +
            "zero-shot detection of what the text says (\"wooden block\"), no training, slower.",
            "Vision 2D")
    { }

    public override Guid ComponentGuid => new("ab4f76a2-d950-402e-b99c-05c6fd961e1f");
    public override GH_Exposure Exposure => GH_Exposure.primary;
    protected override Bitmap Icon => VisionIcons.Get("D", VisionIcons.Vision2D);

    protected override void RegisterInputParams(GH_InputParamManager p)
    {
        p.AddGenericParameter("Image", "Image", "An Image from a camera component or Load Image.", GH_ParamAccess.item);
        p.AddTextParameter("Prompt", "Prompt", "Optional: what to find, in English, one object per item (\"wooden block\"). Empty uses RF-DETR's classes.", GH_ParamAccess.list);
        p.AddTextParameter("Classes", "Classes", "Optional: which classes to keep (\"person\", \"cup\").", GH_ParamAccess.list);
        p.AddNumberParameter("Threshold", "Threshold", "Lowest score kept, 0 to 1. Empty: 0.5 for RF-DETR, 0.1 for OWLv2 (its scores run lower).", GH_ParamAccess.item);
        p[1].Optional = p[2].Optional = p[3].Optional = true;
    }

    protected override void RegisterOutputParams(GH_OutputParamManager p)
    {
        p.AddGenericParameter("Detections", "Detections", "Detection2D list, best first.", GH_ParamAccess.list);
        p.AddGenericParameter("Preview", "Preview", "The picture with the detections drawn on it.", GH_ParamAccess.item);
        p.AddTextParameter("Status", "Status", "What was found, by which model, how fast.", GH_ParamAccess.item);
    }

    protected override void SolveInstance(IGH_DataAccess da)
    {
        object? o = null;
        if (!da.GetData(0, ref o)) return;
        var image = Geo.Image(o);
        if (image is null) { AddRuntimeMessage(GH_RuntimeMessageLevel.Error, "Image expects an Image."); return; }
        var prompts = new List<string>();
        da.GetDataList(1, prompts);
        prompts = prompts.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim()).ToList();
        var classes = new List<string>();
        da.GetDataList(2, classes);
        double threshold = double.NaN;
        da.GetData(3, ref threshold);
        bool prompted = prompts.Count > 0;
        if (double.IsNaN(threshold)) threshold = prompted ? 0.1 : 0.5;
        string key = $"{Models.KeyOf(image)}|{string.Join("/", prompts)}|{threshold}";
        string[] models = prompted ? [Models.Owl] : [Models.RfDetr];
        if (!Compute(da, key, models, cancel =>
        {
            var rgb = RgbImage.Of(image);
            List<Detection2D> found;
            string where;
            if (prompted)
            {
                var s = ModelRuntime.Get(this, Models.Owl, "model_fp16.onnx");
                var all = TextDetector.Detect(s, Models.Tokenizer(), rgb, prompts, Math.Min(threshold, 0.01));
                found = all.Where(d => d.Score >= threshold).ToList();
                where = $"OWLv2 on the {Where(s)}";
                if (found.Count == 0 && all.Count > 0)
                    where += string.Join("", prompts.Select(q => all.Where(d => d.Class == q).OrderByDescending(d => d.Score).FirstOrDefault())
                        .Where(d => d is not null).Select(d => string.Create(CultureInfo.InvariantCulture, $"; best {d!.Class} {d.Score:0.000}")))
                        + "; lower Threshold to keep these";
            }
            else
            {
                var s = ModelRuntime.Get(this, Models.RfDetr, ObjectDetector.FileName);
                var m = ModelCatalog.Get(Models.RfDetr);
                found = ObjectDetector.Detect(s, rgb, threshold, ModelStore.PathOf(m, ObjectDetector.ClassesFile), cancel: cancel);
                where = $"RF-DETR on the {Where(s)}";
            }
            found = found.Select(d => d with { Image = image }).ToList();
            return (found, where, Preview.Draw(rgb, found));
        }, out var result) && result.found is null) return;
        if (result.found is null) return;
        var list = result.found;
        if (classes.Count > 0) list = list.Where(d => classes.Any(c => string.Equals(c.Trim(), d.Class, StringComparison.OrdinalIgnoreCase))).ToList();
        da.SetDataList(0, list.Select(d => new GH_Detection2D(d)));
        da.SetData(1, result.Item3);
        Face(result.Item3);
        var counts = list.GroupBy(d => d.Class).Select(g => $"{g.Count()} {g.Key}");
        da.SetData(2, list.Count == 0 ? $"nothing above {threshold:0.00} ({result.where})" : $"{string.Join(", ", counts)} ({result.where})");
    }
}

/// <summary>Segment Objects: a mask for each box (SAM 2.1), or for picked points.</summary>
public sealed class SegmentObjectsComponent : ModelComponent
{
    public SegmentObjectsComponent()
        : base("Segment Objects", "Segment",
            "Promptable segmentation (SAM 2.1): a mask for each box from Detect Objects, or for each pixel point given. " +
            "The mask gives Locate Objects the object's outline and turn.",
            "Vision 2D")
    { }

    public override Guid ComponentGuid => new("bb4d94df-12de-42d3-a972-66f20726a90e");
    public override GH_Exposure Exposure => GH_Exposure.primary;
    protected override Bitmap Icon => VisionIcons.Get("S", VisionIcons.Vision2D);

    protected override void RegisterInputParams(GH_InputParamManager p)
    {
        p.AddGenericParameter("Image", "Image", "The Image the Detections or Points are in.", GH_ParamAccess.item);
        p.AddGenericParameter("Detections", "Detections", "Optional: Detection2D whose boxes are the prompts.", GH_ParamAccess.list);
        p.AddPointParameter("Points", "Points", "Optional: pixel points (x right, y down, as Deconstruct Detection2D), one object each.", GH_ParamAccess.list);
        p[1].Optional = p[2].Optional = true;
    }

    protected override void RegisterOutputParams(GH_OutputParamManager p)
    {
        p.AddGenericParameter("Detections", "Detections", "Detection2D with masks; the box becomes the mask's rotated box.", GH_ParamAccess.list);
        p.AddGenericParameter("Preview", "Preview", "The picture with the masks drawn on it.", GH_ParamAccess.item);
        p.AddTextParameter("Status", "Status", "How many masks, how fast.", GH_ParamAccess.item);
    }

    protected override void SolveInstance(IGH_DataAccess da)
    {
        object? o = null;
        if (!da.GetData(0, ref o)) return;
        var image = Geo.Image(o);
        if (image is null) { AddRuntimeMessage(GH_RuntimeMessageLevel.Error, "Image expects an Image."); return; }
        var raw = new List<object>();
        da.GetDataList(1, raw);
        var dets = Models.Detections2D(raw).ToList();
        var points = new List<Point3d>();
        da.GetDataList(2, points);
        if (dets.Count == 0 && points.Count == 0)
        {
            AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, "Connect Detections (boxes) or Points to say what to segment.");
            return;
        }
        string key = $"{Models.KeyOf(image)}|{Models.KeyOf(dets)}|{string.Join(";", points.Select(q => $"{q.X:0.0},{q.Y:0.0}"))}";
        if (!Compute(da, key, [Models.Sam], cancel =>
        {
            var rgb = RgbImage.Of(image);
            var enc = ModelRuntime.Get(this, Models.Sam, "vision_encoder_fp16.onnx");
            var dec = ModelRuntime.Get(this, Models.Sam, "prompt_encoder_mask_decoder_fp16.onnx");
            var emb = Segmenter.Encode(enc, image.Frame, rgb);
            var output = new List<Detection2D>();
            int lost = 0;
            foreach (var d in dets)
            {
                cancel.ThrowIfCancellationRequested();
                var (mask, iou, _) = Segmenter.Segment(dec, emb, rgb.Width, rgb.Height, d.Box.Bounds(), []);
                if (mask is null) { lost++; continue; }
                output.Add(d with { Mask = mask, Box = mask.MinAreaBox(), Image = image });
            }
            foreach (var q in points)
            {
                cancel.ThrowIfCancellationRequested();
                var (mask, iou, _) = Segmenter.Segment(dec, emb, rgb.Width, rgb.Height, null, [(q.X, q.Y, 1)]);
                if (mask is null) { lost++; continue; }
                output.Add(new Detection2D { Class = "point", Score = iou, Box = mask.MinAreaBox(), Mask = mask, Image = image, Model = "SAM 2.1 small" });
            }
            return (output, lost, Preview.Draw(rgb, output), Where(enc));
        }, out var r) && r.output is null) return;
        if (r.output is null) return;
        da.SetDataList(0, r.output.Select(d => new GH_Detection2D(d)));
        da.SetData(1, r.Item3);
        Face(r.Item3);
        da.SetData(2, $"{r.output.Count} masks" + (r.lost > 0 ? $", {r.lost} prompts gave no mask" : "") + $" (SAM 2.1 on the {r.Item4})");
    }
}

/// <summary>Estimate Human Pose: body keypoints per person box, optional hand keypoints and open palm / fist.</summary>
public sealed class EstimateHumanPoseComponent : ModelComponent
{
    public EstimateHumanPoseComponent()
        : base("Estimate Human Pose", "HumanPose",
            "Human pose estimation (RTMPose): 17 body keypoints for each person box; with Hands also 21 keypoints per hand " +
            "and whether the hand is open or a fist.",
            "Vision 2D")
    { }

    public override Guid ComponentGuid => new("e6d98cd3-e58d-40e0-b999-2bc4e551c41c");
    public override GH_Exposure Exposure => GH_Exposure.primary;
    protected override Bitmap Icon => VisionIcons.Get("H", VisionIcons.Vision2D);

    protected override void RegisterInputParams(GH_InputParamManager p)
    {
        p.AddGenericParameter("Image", "Image", "The Image.", GH_ParamAccess.item);
        p.AddGenericParameter("Detections", "Detections", "The people boxes (Detect Objects, class person). Empty: the whole picture is one person.", GH_ParamAccess.list);
        p.AddBooleanParameter("Hands", "Hands", "Also find hand keypoints and the gesture.", GH_ParamAccess.item, false);
        p[1].Optional = true;
    }

    protected override void RegisterOutputParams(GH_OutputParamManager p)
    {
        p.AddGenericParameter("Detections", "Detections", "Detection2D with keypoints: one per person, and with Hands one per hand.", GH_ParamAccess.list);
        p.AddTextParameter("Gesture", "Gesture", "Per hand: open, fist or none (with Hands).", GH_ParamAccess.list);
        p.AddGenericParameter("Preview", "Preview", "The picture with the skeletons drawn on it.", GH_ParamAccess.item);
        p.AddTextParameter("Status", "Status", "How many people and hands.", GH_ParamAccess.item);
    }

    protected override void SolveInstance(IGH_DataAccess da)
    {
        object? o = null;
        if (!da.GetData(0, ref o)) return;
        var image = Geo.Image(o);
        if (image is null) { AddRuntimeMessage(GH_RuntimeMessageLevel.Error, "Image expects an Image."); return; }
        var raw = new List<object>();
        da.GetDataList(1, raw);
        var people = Models.Detections2D(raw).ToList();
        bool hands = false;
        da.GetData(2, ref hands);
        string key = $"{Models.KeyOf(image)}|{Models.KeyOf(people)}|{hands}";
        string[] models = hands ? [Models.Body, Models.Hand] : [Models.Body];
        if (!Compute(da, key, models, cancel =>
        {
            var rgb = RgbImage.Of(image);
            var body = ModelRuntime.Get(this, Models.Body, "end2end.onnx");
            var hand = hands ? ModelRuntime.Get(this, Models.Hand, "end2end.onnx") : null;
            var boxes = people.Count > 0
                ? people.Select(d => (d, d.Box.Bounds())).ToList()
                : [(null as Detection2D, (0.0, 0.0, (double)rgb.Width, (double)rgb.Height))];
            var output = new List<Detection2D>();
            var gestures = new List<string>();
            foreach (var (d, box) in boxes)
            {
                cancel.ThrowIfCancellationRequested();
                var k = PoseEstimator.Run(body, rgb, box, PoseEstimator.Body17);
                double score = k.Average(p => p.Score);
                var person = d is null
                    ? new Detection2D { Class = "person", Score = score, Box = Box2D.FromCorners(box.Item1, box.Item2, box.Item3, box.Item4), Model = "RTMPose-m" }
                    : d;
                output.Add(person with { Keypoints = k, Image = image });
                if (hand is null) continue;
                foreach (bool left in new[] { true, false })
                {
                    if (PoseEstimator.HandBox(k, left) is not { } hb) { gestures.Add((left ? "left" : "right") + ": none"); continue; }
                    var hk = PoseEstimator.Run(hand, rgb, hb, PoseEstimator.Hand21);
                    string g = PoseEstimator.Gesture(hk);
                    gestures.Add((left ? "left" : "right") + ": " + g);
                    output.Add(new Detection2D
                    {
                        Class = left ? "left hand" : "right hand", Score = hk.Average(p => p.Score), Box = Box2D.FromCorners(hb.X0, hb.Y0, hb.X1, hb.Y1),
                        Keypoints = hk, Image = image, Model = "RTMPose-m hand",
                    });
                }
            }
            return (output, gestures, Preview.Draw(rgb, output));
        }, out var r) && r.output is null) return;
        if (r.output is null) return;
        da.SetDataList(0, r.output.Select(d => new GH_Detection2D(d)));
        da.SetDataList(1, r.gestures);
        da.SetData(2, r.Item3);
        Face(r.Item3);
        int n = r.output.Count(d => d.Class == "person");
        da.SetData(3, $"{n} people" + (hands ? ", " + string.Join(", ", r.gestures) : ""));
    }
}
