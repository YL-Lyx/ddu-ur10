using System.Globalization;
using DDU.UR10.Core.Kinematics;
using DDU.UR10.Vision.Geometry;
using DDU.UR10.Vision.Imaging;
using DDU.UR10.Vision.Inference;

namespace DDU.UR10.Vision.Perception;

/// <summary>
/// Depth Anything 3 (Metric-Large, or Base for relative depth), 504 x 504 input. The picture is scaled so its short side
/// is 504 and covered by overlapping 504 x 504 tiles along the long side (each tile a centre-crop as verified in
/// reference/da3-metric-large.py), blended where they overlap, so the depth covers the whole picture.
/// Metric depth in metres = output * f_net / 300, f_net = focal length in pixels at the network's scale.
/// </summary>
public static class DepthEstimator
{
    public const int Size = 504;
    static readonly float[] Mean = [0.485f, 0.456f, 0.406f];
    static readonly float[] Std = [0.229f, 0.224f, 0.225f];

    /// <summary>Depth for the whole picture, at the network's scale (short side 504). Metres for the metric model;
    /// for the Base model the values are relative (scale unknown) and <paramref name="metric"/> must be false.</summary>
    public static DepthImage Estimate(ModelSession session, RgbImage rgb, CameraInfo info, bool metric, CancellationToken cancel = default,
        bool tiled = true)
    {
        if (!tiled) return Single(session, rgb, info, metric);
        double s = Size / (double)Math.Min(rgb.Width, rgb.Height);
        int rw = Math.Max(Size, (int)Math.Round(rgb.Width * s)), rh = Math.Max(Size, (int)Math.Round(rgb.Height * s));
        var scaled = rgb.Resize(rw, rh);
        bool portrait = rh > rw;
        int length = portrait ? rh : rw;
        int tiles = length <= Size ? 1 : (int)Math.Ceiling((length - Size) / (Size * 0.75)) + 1;
        var acc = new float[rw * rh];
        var weight = new float[rw * rh];
        string input = session.Inputs[0].Name;
        string output = session.Outputs.FirstOrDefault(o => o.Name == "depth")?.Name ?? session.Outputs[0].Name;
        for (int t = 0; t < tiles; t++)
        {
            cancel.ThrowIfCancellationRequested();
            int offset = tiles == 1 ? (length - Size) / 2 : (int)Math.Round(t * (length - Size) / (double)(tiles - 1));
            int x0 = portrait ? (rw - Size) / 2 : offset, y0 = portrait ? offset : (rh - Size) / 2;
            var crop = scaled.Crop(x0, y0, Size, Size);
            var result = session.Run([new Tensor(input, crop.ToChw(Mean, Std), [1, 3, Size, Size])], [output]);
            var d = result[output].Floats;
            for (int y = 0; y < Size; y++)
                for (int x = 0; x < Size; x++)
                {
                    int gx = x0 + x, gy = y0 + y;
                    if (gx < 0 || gy < 0 || gx >= rw || gy >= rh) continue;
                    // feather towards the tile's ends along the long side, so seams blend
                    int along = portrait ? y : x;
                    float w = tiles == 1 ? 1 : Math.Max(0.02f, Math.Min(along + 1, Size - along) / (Size * 0.25f));
                    w = Math.Min(w, 1);
                    acc[gy * rw + gx] += d[y * Size + x] * w;
                    weight[gy * rw + gx] += w;
                }
        }
        double fNet = info.Fx * rw / info.Width;
        var metres = new float[rw * rh];
        for (int i = 0; i < metres.Length; i++)
        {
            float v = weight[i] > 0 ? acc[i] / weight[i] : 0;
            metres[i] = metric ? (float)(v * fNet / 300.0) : v;
        }
        string source = metric
            ? string.Create(CultureInfo.InvariantCulture, $"Depth Anything 3 Metric-Large, f {info.Fx:0} px{(info.Source == "estimated" ? " (guessed)" : "")}")
            : "Depth Anything 3 Base (relative)";
        return new DepthImage(rw, rh, metres, measured: false, source);
    }

    /// <summary>
    /// One pass for live use (about a third of the tiled time on a portrait picture): the whole picture scaled so its long
    /// side is 504, centred in the 504 x 504 input on the mean colour (0 after normalising), keeping the aspect so the
    /// focal length stays exact. The depth covers the picture at that scale (284 x 504 for 540 x 960).
    /// </summary>
    static DepthImage Single(ModelSession session, RgbImage rgb, CameraInfo info, bool metric)
    {
        double s = Size / (double)Math.Max(rgb.Width, rgb.Height);
        int cw = Math.Max(1, (int)Math.Round(rgb.Width * s)), ch = Math.Max(1, (int)Math.Round(rgb.Height * s));
        int x0 = (Size - cw) / 2, y0 = (Size - ch) / 2;
        var chw = rgb.Resize(cw, ch).ToChw(Mean, Std);
        var input = new float[3 * Size * Size];
        for (int c = 0; c < 3; c++)
            for (int y = 0; y < ch; y++)
                Array.Copy(chw, (c * ch + y) * cw, input, (c * Size + y0 + y) * Size + x0, cw);
        string inName = session.Inputs[0].Name;
        string output = session.Outputs.FirstOrDefault(o => o.Name == "depth")?.Name ?? session.Outputs[0].Name;
        var d = session.Run([new Tensor(inName, input, [1, 3, Size, Size])], [output])[output].Floats;
        double fNet = info.Fx * cw / info.Width;
        var metres = new float[cw * ch];
        for (int y = 0; y < ch; y++)
            for (int x = 0; x < cw; x++)
            {
                float v = d[(y0 + y) * Size + x0 + x];
                metres[y * cw + x] = metric ? (float)(v * fNet / 300.0) : v;
            }
        string source = metric
            ? string.Create(CultureInfo.InvariantCulture, $"Depth Anything 3 Metric-Large (one pass), f {info.Fx:0} px{(info.Source == "estimated" ? " (guessed)" : "")}")
            : "Depth Anything 3 Base (relative, one pass)";
        return new DepthImage(cw, ch, metres, measured: false, source);
    }

    /// <summary>
    /// Scale correction with a known plane (the Work Plane): every pixel whose ray meets the plane has an expected depth;
    /// the median ratio expected / estimated over the pixels that agree within 15 % (the plane's own pixels) is the scale.
    /// Returns the corrected depth and the scale, or the input and NaN when the plane is not in view.
    /// </summary>
    public static (DepthImage Depth, double Scale, int Pixels) CorrectScale(DepthImage depth, CameraImage image, in Pose plane)
    {
        if (image.Camera is not Pose cam) return (depth, double.NaN, 0);
        var info = image.InfoOrGuess;
        var ratios = new List<double>();
        int step = Math.Max(1, (int)Math.Sqrt(depth.Width * depth.Height / 20000.0));
        for (int y = 0; y < depth.Height; y += step)
            for (int x = 0; x < depth.Width; x += step)
            {
                float d = depth.Metres[y * depth.Width + x];
                if (!(d > 0)) continue;
                double u = (x + 0.5) * image.Width / depth.Width - 0.5, v = (y + 0.5) * image.Height / depth.Height - 0.5;
                var dir = info.Ray(u, v);
                var ray = new Ray3(cam.Origin(), cam.Rotate(dir));
                if (Planes.Intersect(ray, plane) is not V3 p) continue;
                double expectedZ = cam.ApplyBack(p).Z;
                ratios.Add(expectedZ / d);
            }
        if (ratios.Count < 50) return (depth, double.NaN, 0);
        ratios.Sort();
        // The plane's pixels form the largest cluster of ratios: take the densest 30 % window.
        int window = Math.Max(10, ratios.Count * 3 / 10), best = 0;
        double bestSpread = double.MaxValue;
        for (int i = 0; i + window < ratios.Count; i += Math.Max(1, ratios.Count / 500))
        {
            double spread = ratios[i + window] / ratios[i];
            if (spread < bestSpread) { bestSpread = spread; best = i; }
        }
        double centre = ratios[best + window / 2];
        var agree = ratios.Where(r => Math.Abs(r / centre - 1) < 0.15).ToList();
        double scale = agree[agree.Count / 2];
        var corrected = depth.Scaled(scale, depth.Source + string.Create(CultureInfo.InvariantCulture, $", scale x{scale:0.000} from the Work Plane"));
        return (corrected, scale, agree.Count);
    }
}
