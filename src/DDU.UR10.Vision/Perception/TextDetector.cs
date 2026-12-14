using DDU.UR10.Vision.Imaging;
using DDU.UR10.Vision.Inference;

namespace DDU.UR10.Vision.Perception;

/// <summary>
/// OWLv2 base (open-vocabulary detection from text prompts). Preprocessing as Owlv2ImageProcessor: the picture is
/// padded to a square at the bottom and right with grey (0.5), resized to 960 x 960 and normalised with CLIP's mean
/// and std. The 3600 patch boxes (cx, cy, w, h relative to the padded square) are scored per prompt with a sigmoid.
/// </summary>
public static class TextDetector
{
    public const int Size = 960;
    static readonly float[] Mean = [0.48145466f, 0.4578275f, 0.40821073f];
    static readonly float[] Std = [0.26862954f, 0.26130258f, 0.27577711f];

    public static List<Detection2D> Detect(ModelSession session, ClipTokenizer tokenizer, RgbImage rgb, IReadOnlyList<string> prompts,
        double threshold, double nms = 0.3)
    {
        if (prompts.Count == 0) return [];
        int side = Math.Max(rgb.Width, rgb.Height);
        var square = rgb.Crop(0, 0, side, side, fill: 128);   // grey 0.5 at the bottom and right, as the HF processor
        var input = square.Resize(Size, Size).ToChw(Mean, Std);
        var ids = new long[prompts.Count * tokenizer.Length];
        var mask = new long[prompts.Count * tokenizer.Length];
        for (int q = 0; q < prompts.Count; q++)
        {
            var (i, m) = tokenizer.Encode(prompts[q]);
            Array.Copy(i, 0, ids, q * tokenizer.Length, tokenizer.Length);
            Array.Copy(m, 0, mask, q * tokenizer.Length, tokenizer.Length);
        }
        var r = session.Run(
        [
            new Tensor("input_ids", ids, [prompts.Count, tokenizer.Length]),
            new Tensor("pixel_values", input, [1, 3, Size, Size]),
            new Tensor("attention_mask", mask, [prompts.Count, tokenizer.Length]),
        ], ["logits", "pred_boxes"]);
        var logits = r["logits"].Floats;
        var boxes = r["pred_boxes"].Floats;
        int n = (int)r["logits"].Shape[1], nq = (int)r["logits"].Shape[2];
        var found = new List<Detection2D>();
        for (int i = 0; i < n; i++)
        {
            int best = 0;
            for (int q = 1; q < nq; q++) if (logits[i * nq + q] > logits[i * nq + best]) best = q;
            double score = 1 / (1 + Math.Exp(-logits[i * nq + best]));
            if (score < threshold || best >= prompts.Count) continue;
            double cx = boxes[i * 4] * side, cy = boxes[i * 4 + 1] * side, w = boxes[i * 4 + 2] * side, h = boxes[i * 4 + 3] * side;
            double x0 = Math.Max(0, cx - w / 2), y0 = Math.Max(0, cy - h / 2);
            double x1 = Math.Min(rgb.Width, cx + w / 2), y1 = Math.Min(rgb.Height, cy + h / 2);
            if (x1 - x0 < 2 || y1 - y0 < 2) continue;
            found.Add(new Detection2D { Class = prompts[best], ClassId = best, Score = score, Box = Box2D.FromCorners(x0, y0, x1, y1), Model = "OWLv2 base" });
        }
        return Nms(found, nms);
    }

    /// <summary>Non-maximum suppression per class.</summary>
    public static List<Detection2D> Nms(List<Detection2D> found, double iou)
    {
        var kept = new List<Detection2D>();
        foreach (var d in found.OrderByDescending(d => d.Score))
            if (!kept.Any(k => k.Class == d.Class && k.Box.IoU(d.Box) > iou)) kept.Add(d);
        return kept;
    }
}
