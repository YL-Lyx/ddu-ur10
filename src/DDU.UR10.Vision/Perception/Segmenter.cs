using System.Runtime.CompilerServices;
using DDU.UR10.Vision.Imaging;
using DDU.UR10.Vision.Inference;

namespace DDU.UR10.Vision.Perception;

/// <summary>
/// SAM 2.1 small (onnx-community export, see reference/sam21-small.py): the encoder runs once per picture (1024 x 1024,
/// aspect not kept), the decoder once per prompt (a box, or points with a padding point). The best of the three masks
/// by predicted IoU is kept; its 256 x 256 logits are resized to the picture, mask = logit &gt; 0.
/// </summary>
public static class Segmenter
{
    public const int Size = 1024;
    static readonly float[] Mean = [0.485f, 0.456f, 0.406f];
    static readonly float[] Std = [0.229f, 0.224f, 0.225f];
    static readonly ConditionalWeakTable<CameraFrame, Tensor[]> Embeddings = new();

    /// <summary>The encoder's three image embeddings, computed once per frame.</summary>
    public static Tensor[] Encode(ModelSession encoder, CameraFrame frame, RgbImage rgb)
    {
        if (Embeddings.TryGetValue(frame, out var e)) return e;
        var input = rgb.Resize(Size, Size).ToChw(Mean, Std);
        var r = encoder.Run([new Tensor(encoder.Inputs[0].Name, input, [1, 3, Size, Size])], null);
        var list = new[] { "image_embeddings.0", "image_embeddings.1", "image_embeddings.2" }
            .Select(n => r.TryGetValue(n, out var t) ? t : throw new InvalidOperationException($"The SAM encoder has no output {n}.")).ToArray();
        Embeddings.AddOrUpdate(frame, list);
        return list;
    }

    /// <summary>One mask from a box (x0, y0, x1, y1) and/or points (label 1 = object, 0 = background), picture pixels.</summary>
    public static (Mask2D? Mask, double Iou, double ObjectLogit) Segment(ModelSession decoder, Tensor[] embeddings, int width, int height,
        (double X0, double Y0, double X1, double Y1)? box, IReadOnlyList<(double X, double Y, int Label)> points)
    {
        double sx = Size / (double)width, sy = Size / (double)height;
        var pts = points.Select(p => (p.X * sx, p.Y * sy, (long)p.Label)).ToList();
        float[] boxes;
        long[] boxShape;
        if (box is { } b)
        {
            boxes = [(float)(b.X0 * sx), (float)(b.Y0 * sy), (float)(b.X1 * sx), (float)(b.Y1 * sy)];
            boxShape = [1, 1, 4];
        }
        else
        {
            pts.Add((0, 0, -1));   // padding point, as SAM 2 does whenever no box is given
            boxes = [];
            boxShape = [1, 0, 4];
        }
        var inputs = new List<Tensor>
        {
            new("input_points", pts.SelectMany(p => new[] { (float)p.Item1, (float)p.Item2 }).ToArray(), [1, 1, pts.Count, 2]),
            new("input_labels", pts.Select(p => p.Item3).ToArray(), [1, 1, pts.Count]),
            new("input_boxes", boxes, boxShape),
            embeddings[0] with { Name = "image_embeddings.0" },
            embeddings[1] with { Name = "image_embeddings.1" },
            embeddings[2] with { Name = "image_embeddings.2" },
        };
        var r = decoder.Run(inputs, null);
        var iou = r["iou_scores"].Floats;
        var masks = r["pred_masks"];
        int n = iou.Length;
        int best = 0;
        for (int i = 1; i < n; i++) if (iou[i] > iou[best]) best = i;
        int mh = (int)masks.Shape[^2], mw = (int)masks.Shape[^1];
        var logits = masks.Floats.AsSpan(best * mh * mw, mh * mw).ToArray();
        double obj = r.TryGetValue("object_score_logits", out var o) ? o.Floats[0] : 1;
        var mask = Mask2D.FromMap(logits, mw, mh, width, height, 0f)?.LargestRegion();
        return (mask, iou[best], obj);
    }
}
