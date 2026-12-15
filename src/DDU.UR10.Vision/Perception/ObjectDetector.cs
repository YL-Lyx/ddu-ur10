using System.Text.Json;
using DDU.UR10.Vision.Imaging;
using DDU.UR10.Vision.Inference;

namespace DDU.UR10.Vision.Perception;

/// <summary>
/// RF-DETR Seg Small (COCO), input 384 x 384: the picture is resized to the square (aspect not kept), RGB / 255 with
/// ImageNet mean and std. Outputs per query: box (cx, cy, w, h relative to the picture), 91 class logits (index =
/// COCO category id, names in classes.json) and 96 x 96 mask logits. As rfdetr's PostProcess: sigmoid, the best
/// (query, class) pairs above the threshold, masks resized to the picture, mask = logit &gt; 0.
/// </summary>
public static class ObjectDetector
{
    public const string FileName = "rfdetr-seg-small.onnx";
    public const string ClassesFile = "classes.json";
    static readonly float[] Mean = [0.485f, 0.456f, 0.406f];
    static readonly float[] Std = [0.229f, 0.224f, 0.225f];
    static readonly Dictionary<string, Dictionary<int, string>> Names = new();

    public static Dictionary<int, string> ClassNames(string classesJson)
    {
        lock (Names)
        {
            if (Names.TryGetValue(classesJson, out var n)) return n;
            var raw = File.Exists(classesJson)
                ? JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(classesJson)) ?? new()
                : new Dictionary<string, string>();
            n = raw.ToDictionary(kv => int.Parse(kv.Key, System.Globalization.CultureInfo.InvariantCulture), kv => kv.Value);
            Names[classesJson] = n;
            return n;
        }
    }

    public static List<Detection2D> Detect(ModelSession session, RgbImage rgb, double threshold, string classesJson, bool masks = true, CancellationToken cancel = default)
    {
        var shape = session.Inputs[0].Shape;
        int size = shape.Length == 4 && shape[3] > 0 ? (int)shape[3] : 384;
        var input = rgb.Resize(size, size).ToChw(Mean, Std);
        var r = session.Run([new Tensor(session.Inputs[0].Name, input, [1, 3, size, size])], null);
        var boxes = r["dets"].Floats;
        var logits = r["labels"];
        int nq = (int)logits.Shape[1], nc = (int)logits.Shape[2];
        var l = logits.Floats;
        var names = ClassNames(classesJson);
        // every (query, class) pair above the threshold, best first, at most one per query and class
        var picks = new List<(int Q, int C, double S)>();
        for (int q = 0; q < nq; q++)
            for (int c = 0; c < nc; c++)
            {
                double s = 1 / (1 + Math.Exp(-l[q * nc + c]));
                if (s > threshold) picks.Add((q, c, s));
            }
        picks.Sort((a, b) => b.S.CompareTo(a.S));
        if (picks.Count > 100) picks.RemoveRange(100, picks.Count - 100);
        Tensor? m = masks && r.TryGetValue("masks", out var mt) ? mt : null;
        var found = new List<Detection2D>();
        foreach (var (q, c, s) in picks)
        {
            cancel.ThrowIfCancellationRequested();
            double cx = boxes[q * 4] * rgb.Width, cy = boxes[q * 4 + 1] * rgb.Height;
            double w = boxes[q * 4 + 2] * rgb.Width, h = boxes[q * 4 + 3] * rgb.Height;
            double x0 = Math.Max(0, cx - w / 2), y0 = Math.Max(0, cy - h / 2), x1 = Math.Min(rgb.Width, cx + w / 2), y1 = Math.Min(rgb.Height, cy + h / 2);
            if (x1 - x0 < 1 || y1 - y0 < 1) continue;
            Mask2D? mask = null;
            if (m is not null)
            {
                int mh = (int)m.Shape[2], mw = (int)m.Shape[3];
                var map = m.Floats.AsSpan(q * mh * mw, mh * mw).ToArray();
                // the map covers the whole picture; only the box with a 15 % margin is looked at, and stray specks
                // away from the object are dropped
                double mx = (x1 - x0) * 0.15 + 2, my = (y1 - y0) * 0.15 + 2;
                mask = Mask2D.FromMap(map, mw, mh, rgb.Width, rgb.Height, 0f, only: (x0 - mx, y0 - my, x1 + mx, y1 + my))?.LargestRegion();
            }
            found.Add(new Detection2D
            {
                Class = names.TryGetValue(c, out var name) ? name : $"class {c}", ClassId = c, Score = s,
                Box = Box2D.FromCorners(x0, y0, x1, y1), Mask = mask, Model = "RF-DETR Seg Small",
            });
        }
        return found;
    }
}
