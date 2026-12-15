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

    /// <summary>The 80 COCO classes RF-DETR knows; any other name goes to OWLv2.</summary>
    public static readonly HashSet<string> Coco = new(StringComparer.OrdinalIgnoreCase)
    {
        "person", "bicycle", "car", "motorcycle", "airplane", "bus", "train", "truck", "boat", "traffic light", "fire hydrant",
        "stop sign", "parking meter", "bench", "bird", "cat", "dog", "horse", "sheep", "cow", "elephant", "bear", "zebra", "giraffe",
        "backpack", "umbrella", "handbag", "tie", "suitcase", "frisbee", "skis", "snowboard", "sports ball", "kite", "baseball bat",
        "baseball glove", "skateboard", "surfboard", "tennis racket", "bottle", "wine glass", "cup", "fork", "knife", "spoon", "bowl",
        "banana", "apple", "sandwich", "orange", "broccoli", "carrot", "hot dog", "pizza", "donut", "cake", "chair", "couch",
        "potted plant", "bed", "dining table", "toilet", "tv", "laptop", "mouse", "remote", "keyboard", "cell phone", "microwave",
        "oven", "toaster", "sink", "refrigerator", "book", "clock", "vase", "scissors", "teddy bear", "hair drier", "toothbrush",
    };

    /// <summary>RF-DETR boxes (no masks: boxes are for what and where; Locate and grasping make their own outline).</summary>
    public static List<Detection2D> FindCoco(ModelComponent owner, RgbImage rgb, double threshold, CancellationToken cancel)
    {
        var s = ModelRuntime.Get(owner, RfDetr, ObjectDetector.FileName);
        var m = ModelCatalog.Get(RfDetr);
        return ObjectDetector.Detect(s, rgb, threshold, ModelStore.PathOf(m, ObjectDetector.ClassesFile), masks: false, cancel: cancel);
    }
}

/// <summary>Detect Objects: what is in the picture and where (boxes). COCO names go to RF-DETR, other words to OWLv2.</summary>
public sealed class DetectObjectsComponent : ModelComponent
{
    public DetectObjectsComponent()
        : base("Detect Objects", "Detect",
            "Object detection: what is in the picture and where. Objects names what to find, one per item: names of the 80 COCO " +
            "classes (\"cup\", \"person\") go to RF-DETR (fast), any other words (\"wooden block\") to OWLv2 (zero-shot, slower). " +
            "Empty: everything RF-DETR knows. The picture with the boxes is shown on the component.",
            "Vision 2D")
    { }

    public override Guid ComponentGuid => new("ab4f76a2-d950-402e-b99c-05c6fd961e1f");
    public override GH_Exposure Exposure => GH_Exposure.primary;
    protected override Bitmap Icon => VisionIcons.DetectObjects;

    protected override void RegisterInputParams(GH_InputParamManager p)
    {
        p.AddGenericParameter("Image", "Image", "Phone Camera's Image (or Load Image).", GH_ParamAccess.item);
        p.AddTextParameter("Objects", "Objects", "What to find, in English, one per item. Empty: the 80 COCO classes.", GH_ParamAccess.list);
        p.AddNumberParameter("Threshold", "Threshold", "Lowest score kept, 0 to 1. Empty: 0.5 for RF-DETR, 0.1 for OWLv2 (its scores run lower).", GH_ParamAccess.item);
        p[1].Optional = p[2].Optional = true;
    }

    protected override void RegisterOutputParams(GH_OutputParamManager p) =>
        p.AddGenericParameter("Detections", "Detections", "Detection2D list, best first: class, score, box, and the Image (for Locate Objects).", GH_ParamAccess.list);

    protected override void SolveInstance(IGH_DataAccess da)
    {
        object? o = null;
        if (!da.GetData(0, ref o)) return;
        var image = Geo.Image(o);
        if (image is null) { AddRuntimeMessage(GH_RuntimeMessageLevel.Error, "Image expects an Image from Phone Camera or Load Image."); return; }
        var objects = new List<string>();
        da.GetDataList(1, objects);
        objects = objects.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        double threshold = double.NaN;
        da.GetData(2, ref threshold);
        var coco = objects.Where(Models.Coco.Contains).ToList();
        var words = objects.Where(x => !Models.Coco.Contains(x)).ToList();
        bool rf = objects.Count == 0 || coco.Count > 0, owl = words.Count > 0;
        double rfMin = double.IsNaN(threshold) ? 0.5 : threshold, owlMin = double.IsNaN(threshold) ? 0.1 : threshold;
        string key = $"{Models.KeyOf(image)}|{string.Join("/", objects)}|{threshold}";
        var models = new List<string>();
        if (rf) models.Add(Models.RfDetr);
        if (owl) models.Add(Models.Owl);
        if (!Compute(da, key, models, cancel =>
        {
            var rgb = RgbImage.Of(image);
            var found = new List<Detection2D>();
            var notes = new List<string>();
            if (rf)
            {
                var d = Models.FindCoco(this, rgb, rfMin, cancel);
                if (coco.Count > 0) d = d.Where(x => coco.Contains(x.Class, StringComparer.OrdinalIgnoreCase)).ToList();
                found.AddRange(d);
            }
            if (owl)
            {
                var s = ModelRuntime.Get(this, Models.Owl, "model_fp16.onnx");
                var all = TextDetector.Detect(s, Models.Tokenizer(), rgb, words, Math.Min(owlMin, 0.01));
                found.AddRange(all.Where(d => d.Score >= owlMin));
                foreach (var w in words.Where(w => !found.Any(d => d.Class == w)))
                    if (all.Where(d => d.Class == w).OrderByDescending(d => d.Score).FirstOrDefault() is { } best)
                        notes.Add(string.Create(CultureInfo.InvariantCulture, $"best {w} {best.Score:0.000}: lower Threshold to keep it"));
            }
            found = found.OrderByDescending(d => d.Score).Select(d => d with { Image = image }).ToList();
            var counts = found.GroupBy(d => d.Class).Select(g => $"{g.Count()} {g.Key}");
            string caption = found.Count == 0 ? "nothing found" + (notes.Count > 0 ? "; " + string.Join("; ", notes) : "") : string.Join(", ", counts);
            return (found, notes, Preview.Draw(rgb, found, caption));
        }, out var result) && result.found is null) return;
        if (result.found is null) return;
        da.SetDataList(0, result.found.Select(d => new GH_Detection2D(d)));
        foreach (var n in result.notes) AddRuntimeMessage(GH_RuntimeMessageLevel.Remark, n);
        Face(result.Item3);
    }
}

/// <summary>Estimate Human Pose: people's body keypoints, optional hand keypoints and open palm / fist.</summary>
public sealed class EstimateHumanPoseComponent : ModelComponent
{
    public EstimateHumanPoseComponent()
        : base("Estimate Human Pose", "HumanPose",
            "Human pose estimation (RTMPose): 17 body keypoints for each person; with Hands also 21 keypoints per hand and " +
            "whether it is open or a fist. Finds the people itself (RF-DETR), or takes them from Detect Objects.",
            "Vision 2D")
    { }

    public override Guid ComponentGuid => new("e6d98cd3-e58d-40e0-b999-2bc4e551c41c");
    public override GH_Exposure Exposure => GH_Exposure.primary;
    protected override Bitmap Icon => VisionIcons.HumanPose;

    protected override void RegisterInputParams(GH_InputParamManager p)
    {
        p.AddGenericParameter("Image", "Image", "Phone Camera's Image (or Load Image).", GH_ParamAccess.item);
        p.AddGenericParameter("People", "People", "Optional: person Detections from Detect Objects. Empty: the people are found here.", GH_ParamAccess.list);
        p.AddBooleanParameter("Hands", "Hands", "Also find hand keypoints and the gesture.", GH_ParamAccess.item, false);
        p[1].Optional = true;
    }

    protected override void RegisterOutputParams(GH_OutputParamManager p)
    {
        p.AddGenericParameter("People", "People", "One Detection2D per person, with the 17 body keypoints (for Locate Objects).", GH_ParamAccess.list);
        p.AddGenericParameter("Hands", "Hands", "One Detection2D per hand found (left hand, right hand), with 21 keypoints.", GH_ParamAccess.list);
        p.AddTextParameter("Gestures", "Gestures", "open or fist, one per hand, same order as Hands.", GH_ParamAccess.list);
    }

    protected override void SolveInstance(IGH_DataAccess da)
    {
        object? o = null;
        if (!da.GetData(0, ref o)) return;
        var image = Geo.Image(o);
        if (image is null) { AddRuntimeMessage(GH_RuntimeMessageLevel.Error, "Image expects an Image from Phone Camera or Load Image."); return; }
        var raw = new List<object>();
        da.GetDataList(1, raw);
        var given = Models.Detections2D(raw).Where(d => string.Equals(d.Class, "person", StringComparison.OrdinalIgnoreCase)).ToList();
        bool hands = false;
        da.GetData(2, ref hands);
        string key = $"{Models.KeyOf(image)}|{Models.KeyOf(given)}|{hands}|{raw.Count}";
        var models = new List<string> { Models.Body };
        if (raw.Count == 0) models.Add(Models.RfDetr);
        if (hands) models.Add(Models.Hand);
        if (!Compute(da, key, models, cancel =>
        {
            var rgb = RgbImage.Of(image);
            var body = ModelRuntime.Get(this, Models.Body, "end2end.onnx");
            var hand = hands ? ModelRuntime.Get(this, Models.Hand, "end2end.onnx") : null;
            var boxes = raw.Count > 0 ? given : Models.FindCoco(this, rgb, 0.5, cancel).Where(d => d.Class == "person").ToList();
            var people = new List<Detection2D>();
            var handList = new List<Detection2D>();
            var gestures = new List<string>();
            foreach (var d in boxes)
            {
                cancel.ThrowIfCancellationRequested();
                var k = PoseEstimator.Run(body, rgb, d.Box.Bounds(), PoseEstimator.Body17);
                people.Add(d with { Keypoints = k, Image = image });
                if (hand is null) continue;
                foreach (bool left in new[] { true, false })
                {
                    if (PoseEstimator.HandBox(k, left) is not { } hb) continue;
                    var hk = PoseEstimator.Run(hand, rgb, hb, PoseEstimator.Hand21);
                    gestures.Add(PoseEstimator.Gesture(hk));
                    handList.Add(new Detection2D
                    {
                        Class = left ? "left hand" : "right hand", Score = hk.Average(p => p.Score), Box = Box2D.FromCorners(hb.X0, hb.Y0, hb.X1, hb.Y1),
                        Keypoints = hk, Image = image, Model = "RTMPose-m hand",
                    });
                }
            }
            string caption = $"{people.Count} people" + (hands ? ", " + string.Join(", ", handList.Select((h, i) => $"{h.Class.Split(' ')[0]} {gestures[i]}")) : "");
            return (people, handList, gestures, Preview.Draw(rgb, [.. people, .. handList], caption));
        }, out var r) && r.people is null) return;
        if (r.people is null) return;
        da.SetDataList(0, r.people.Select(d => new GH_Detection2D(d)));
        da.SetDataList(1, r.handList.Select(d => new GH_Detection2D(d)));
        da.SetDataList(2, r.gestures);
        Face(r.Item4);
    }
}

/// <summary>Deconstruct Detection: the parts of a Detection2D or Detection3D.</summary>
public sealed class DeconstructDetectionComponent : GH_Component
{
    public DeconstructDetectionComponent()
        : base("Deconstruct Detection", "DeDetect",
            "Class and score of a detection; for a Detection3D (Locate Objects) also its pose and box in Rhino world.",
            DDU_UR10Info.Tab, "Vision 2D")
    { }

    public override Guid ComponentGuid => new("1f4c8a6e-2d3b-4e7a-9c05-6b8d2e4f7a13");
    public override GH_Exposure Exposure => GH_Exposure.secondary;
    protected override Bitmap Icon => VisionIcons.DeconstructDetection;

    protected override void RegisterInputParams(GH_InputParamManager p) =>
        p.AddGenericParameter("Detection", "Detection", "A Detection2D (Detect Objects, Estimate Human Pose) or Detection3D (Locate Objects).", GH_ParamAccess.item);

    protected override void RegisterOutputParams(GH_OutputParamManager p)
    {
        p.AddTextParameter("Class", "Class", "What it is (the class or the words it was found by).", GH_ParamAccess.item);
        p.AddNumberParameter("Score", "Score", "Confidence 0 to 1.", GH_ParamAccess.item);
        p.AddPlaneParameter("Pose", "Pose", "Detection3D only: the object's pose in Rhino world.", GH_ParamAccess.item);
        p.AddBoxParameter("Box", "Box", "Detection3D only: the object's box in Rhino world (height 0 when not known).", GH_ParamAccess.item);
    }

    protected override void SolveInstance(IGH_DataAccess da)
    {
        object? o = null;
        if (!da.GetData(0, ref o)) return;
        if (Geo.Unwrap<Detection3D>(o) is { } d3)
        {
            double u = PoseConvert.UnitsPerMetre;
            da.SetData(0, d3.Class);
            da.SetData(1, d3.Score);
            da.SetData(2, PoseConvert.ToPlane(d3.Pose, u));
            da.SetData(3, Geo.BoxOf(d3, u));
        }
        else if (Geo.Unwrap<Detection2D>(o) is { } d2)
        {
            da.SetData(0, d2.Class);
            da.SetData(1, d2.Score);
        }
        else AddRuntimeMessage(GH_RuntimeMessageLevel.Error, "Detection expects a Detection2D or Detection3D.");
    }
}
