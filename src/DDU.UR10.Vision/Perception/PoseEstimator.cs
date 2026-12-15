using DDU.UR10.Vision.Imaging;
using DDU.UR10.Vision.Inference;

namespace DDU.UR10.Vision.Perception;

/// <summary>
/// RTMPose (top-down, SimCC), see reference/rtmpose-body-m.py: the person (or hand) box, padded by 1.25 and grown to the
/// model's aspect, is warped to the input size; each keypoint is the argmax of its x and y SimCC vectors / 2.
/// </summary>
public static class PoseEstimator
{
    static readonly float[] Mean = [123.675f, 116.28f, 103.53f];
    static readonly float[] Std = [58.395f, 57.12f, 57.375f];

    public static readonly string[] Body17 =
    [
        "nose", "left_eye", "right_eye", "left_ear", "right_ear", "left_shoulder", "right_shoulder", "left_elbow", "right_elbow",
        "left_wrist", "right_wrist", "left_hip", "right_hip", "left_knee", "right_knee", "left_ankle", "right_ankle",
    ];

    /// <summary>The 21 hand keypoints in RTMPose's (rtmlib's) order and names.</summary>
    public static readonly string[] Hand21 =
    [
        "wrist", "thumb1", "thumb2", "thumb3", "thumb4", "forefinger1", "forefinger2", "forefinger3", "forefinger4",
        "middle_finger1", "middle_finger2", "middle_finger3", "middle_finger4", "ring_finger1", "ring_finger2", "ring_finger3",
        "ring_finger4", "pinky_finger1", "pinky_finger2", "pinky_finger3", "pinky_finger4",
    ];

    /// <summary>Keypoints for one box (x0, y0, x1, y1) in picture pixels.</summary>
    public static List<Keypoint2D> Run(ModelSession session, RgbImage rgb, (double X0, double Y0, double X1, double Y1) box, string[] names)
    {
        var shape = session.Inputs[0].Shape;
        int inH = shape.Length == 4 && shape[2] > 0 ? (int)shape[2] : 256;
        int inW = shape.Length == 4 && shape[3] > 0 ? (int)shape[3] : 192;
        double cx = (box.X0 + box.X1) / 2, cy = (box.Y0 + box.Y1) / 2;
        double sw = (box.X1 - box.X0) * 1.25, sh = (box.Y1 - box.Y0) * 1.25;
        double aspect = inW / (double)inH;
        if (sw > sh * aspect) sh = sw / aspect; else sw = sh * aspect;
        double s = inW / sw;
        // warp: x_in = (x - cx) * s + inW / 2  =>  x = (x_in - inW / 2) / s + cx
        var input = new float[3 * inW * inH];
        int n = inW * inH;
        for (int y = 0; y < inH; y++)
            for (int x = 0; x < inW; x++)
            {
                double srcX = (x - inW * 0.5) / s + cx, srcY = (y - inH * 0.5) / s + cy;
                Sample(rgb, srcX, srcY, out float r, out float g, out float b);
                int i = y * inW + x;
                input[i] = (r - Mean[0]) / Std[0];
                input[n + i] = (g - Mean[1]) / Std[1];
                input[2 * n + i] = (b - Mean[2]) / Std[2];
            }
        var result = session.Run([new Tensor(session.Inputs[0].Name, input, [1, 3, inH, inW])], null);
        var sx = result.Values.First(t => t.Name.EndsWith("x", StringComparison.Ordinal)).Floats;
        var syT = result.Values.First(t => t.Name.EndsWith("y", StringComparison.Ordinal));
        var sy = syT.Floats;
        int k = (int)syT.Shape[1];
        int wx = sx.Length / k, wy = sy.Length / k;
        double split = wx / (double)inW;
        var list = new List<Keypoint2D>(k);
        for (int j = 0; j < k; j++)
        {
            int ix = ArgMax(sx, j * wx, wx, out float vx), iy = ArgMax(sy, j * wy, wy, out float vy);
            double px = ix / split / inW * sw + cx - sw / 2, py = iy / split / inH * sh + cy - sh / 2;
            double score = Math.Clamp(Math.Min(vx, vy), 0, 1);
            list.Add(new Keypoint2D(j < names.Length ? names[j] : $"k{j}", px, py, score));
        }
        return list;
    }

    static int ArgMax(float[] a, int start, int length, out float max)
    {
        int best = 0;
        max = a[start];
        for (int i = 1; i < length; i++)
            if (a[start + i] > max) { max = a[start + i]; best = i; }
        return best;
    }

    static void Sample(RgbImage img, double x, double y, out float r, out float g, out float b)
    {
        int x0 = (int)Math.Floor(x), y0 = (int)Math.Floor(y);
        double fx = x - x0, fy = y - y0;
        r = g = b = 0;
        for (int dy = 0; dy < 2; dy++)
            for (int dx = 0; dx < 2; dx++)
            {
                int xx = x0 + dx, yy = y0 + dy;
                if (xx < 0 || yy < 0 || xx >= img.Width || yy >= img.Height) continue;
                double w = (dx == 0 ? 1 - fx : fx) * (dy == 0 ? 1 - fy : fy);
                int i = (yy * img.Width + xx) * 3;
                r += (float)(img.Rgb[i] * w); g += (float)(img.Rgb[i + 1] * w); b += (float)(img.Rgb[i + 2] * w);
            }
    }

    /// <summary>A hand box from the body's elbow and wrist: centred a little beyond the wrist, as large as the forearm.</summary>
    public static (double X0, double Y0, double X1, double Y1)? HandBox(IReadOnlyList<Keypoint2D> body, bool left)
    {
        if (body.Count < 17) return null;
        var elbow = body[left ? 7 : 8];
        var wrist = body[left ? 9 : 10];
        if (elbow.Score < 0.3 || wrist.Score < 0.3) return null;
        double dx = wrist.X - elbow.X, dy = wrist.Y - elbow.Y, len = Math.Sqrt(dx * dx + dy * dy);
        if (len < 4) return null;
        double cx = wrist.X + dx * 0.35, cy = wrist.Y + dy * 0.35, half = len * 0.6;
        return (cx - half, cy - half, cx + half, cy + half);
    }

    /// <summary>"open", "fist" or "none" from 21 hand keypoints: a finger counts as stretched when its tip is clearly
    /// further from the wrist than its middle joint.</summary>
    public static string Gesture(IReadOnlyList<Keypoint2D> hand)
    {
        if (hand.Count < 21 || hand[0].Score < 0.3) return "none";
        var w = hand[0];
        double D(Keypoint2D p) => Math.Sqrt((p.X - w.X) * (p.X - w.X) + (p.Y - w.Y) * (p.Y - w.Y));
        int stretched = 0, seen = 0;
        foreach (var (pip, tip) in new[] { (6, 8), (10, 12), (14, 16), (18, 20) })
        {
            if (hand[tip].Score < 0.3 || hand[pip].Score < 0.3) continue;
            seen++;
            if (D(hand[tip]) > 1.15 * D(hand[pip])) stretched++;
        }
        if (seen < 3) return "none";
        if (stretched >= 3) return "open";
        if (stretched == 0) return "fist";
        return "none";
    }
}
