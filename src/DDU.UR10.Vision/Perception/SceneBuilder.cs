using DDU.UR10.Core.Kinematics;
using DDU.UR10.Vision.Geometry;
using DDU.UR10.Vision.Imaging;

namespace DDU.UR10.Vision.Perception;

/// <summary>One coloured point of a reconstructed scene, Rhino world in metres.</summary>
public readonly record struct ScenePoint(V3 P, byte R, byte G, byte B, int Views);

/// <summary>
/// 3D reconstruction from several posed Images. With measured depth the depth points are fused. Without, feature
/// matches between the Images are triangulated with the arm's known poses (exact, metric); each Image's model depth
/// (relative scale) is scaled to agree with those points, and the scaled depth points are fused. Fusion averages the
/// points in a voxel grid and keeps voxels seen from enough Images.
/// </summary>
public static class SceneBuilder
{
    /// <summary>A matched pair triangulated: world point, and its pixel in both Images.</summary>
    public readonly record struct Triangulated(V3 P, int ImageA, (double X, double Y) PixelA, int ImageB, (double X, double Y) PixelB);

    /// <summary>Triangulates matches between Images a and b; rejects pairs whose rays meet badly (more than
    /// <paramref name="maxPx"/> reprojection error), lie behind a camera or are nearly parallel.</summary>
    public static List<Triangulated> Triangulate(CameraImage a, int ia, CameraImage b, int ib,
        IEnumerable<((double X, double Y) A, (double X, double Y) B)> pairs, double maxPx = 3)
    {
        var list = new List<Triangulated>();
        if (a.Camera is not Pose ca || b.Camera is not Pose cb) return list;
        var infoA = a.InfoOrGuess;
        var infoB = b.InfoOrGuess;
        foreach (var (pa, pb) in pairs)
        {
            var ra = new Ray3(ca.Origin(), ca.Rotate(infoA.Ray(pa.X, pa.Y)));
            var rb = new Ray3(cb.Origin(), cb.Rotate(infoB.Ray(pb.X, pb.Y)));
            if (Triangulation.Closest([ra, rb], out _) is not V3 p) continue;
            var qa = a.Project(p);
            var qb = b.Project(p);
            if (qa is null || qb is null) continue;
            double ea = Math.Sqrt(Math.Pow(qa.Value.U - pa.X, 2) + Math.Pow(qa.Value.V - pa.Y, 2));
            double eb = Math.Sqrt(Math.Pow(qb.Value.U - pb.X, 2) + Math.Pow(qb.Value.V - pb.Y, 2));
            if (ea > maxPx || eb > maxPx) continue;
            if (ca.ApplyBack(p).Z <= 0.02 || cb.ApplyBack(p).Z <= 0.02) continue;
            list.Add(new Triangulated(p, ia, pa, ib, pb));
        }
        return list;
    }

    /// <summary>The scale that makes an Image's relative depth agree with triangulated points seen in it: the median of
    /// (point depth / model depth); NaN with fewer than 10 points.</summary>
    public static (double Scale, int Points, double Spread) ScaleOf(CameraImage image, int index, DepthImage depth, IEnumerable<Triangulated> points)
    {
        if (image.Camera is not Pose cam) return (double.NaN, 0, double.NaN);
        var ratios = new List<double>();
        foreach (var t in points)
        {
            var px = t.ImageA == index ? t.PixelA : t.ImageB == index ? t.PixelB : default;
            if (t.ImageA != index && t.ImageB != index) continue;
            double d = depth.At(px.X, px.Y, image.Width, image.Height);
            if (!(d > 0)) continue;
            double z = cam.ApplyBack(t.P).Z;
            ratios.Add(z / d);
        }
        if (ratios.Count < 10) return (double.NaN, ratios.Count, double.NaN);
        ratios.Sort();
        double med = ratios[ratios.Count / 2];
        var dev = ratios.Select(r => Math.Abs(r / med - 1)).OrderBy(x => x).ToList();
        return (med, ratios.Count, dev[dev.Count / 2]);
    }

    /// <summary>Fuses the depth of several Images into a voxel grid of <paramref name="spacing"/> metres; a voxel is kept
    /// when at least <paramref name="minViews"/> Images put a point in it or in a neighbouring voxel.</summary>
    public static List<ScenePoint> Fuse(IReadOnlyList<(CameraImage Image, DepthImage Depth)> views, double spacing, int minViews, int maxPointsPerView = 150_000,
        CancellationToken cancel = default)
    {
        var cells = new Dictionary<(long, long, long), (double X, double Y, double Z, double R, double G, double B, int N, int Views, int Last)>();
        for (int vi = 0; vi < views.Count; vi++)
        {
            var (image, depth) = views[vi];
            if (image.Camera is null) continue;
            var rgb = RgbImage.Of(image);
            int step = Math.Max(1, (int)Math.Ceiling(Math.Sqrt(depth.Width * depth.Height / (double)maxPointsPerView)));
            for (int y = 0; y < depth.Height; y += step)
            {
                cancel.ThrowIfCancellationRequested();
                for (int x = 0; x < depth.Width; x += step)
                {
                    if (!(depth.Metres[y * depth.Width + x] > 0)) continue;
                    double u = (x + 0.5) * image.Width / depth.Width - 0.5, v = (y + 0.5) * image.Height / depth.Height - 0.5;
                    if (depth.PointAt(image, u, v) is not V3 p) continue;
                    var key = ((long)Math.Floor(p.X / spacing), (long)Math.Floor(p.Y / spacing), (long)Math.Floor(p.Z / spacing));
                    int ci = (Math.Clamp((int)Math.Round(v), 0, rgb.Height - 1) * rgb.Width + Math.Clamp((int)Math.Round(u), 0, rgb.Width - 1)) * 3;
                    cells.TryGetValue(key, out var c);
                    int views2 = c.N == 0 ? 1 : c.Last == vi ? c.Views : c.Views + 1;
                    cells[key] = (c.X + p.X, c.Y + p.Y, c.Z + p.Z, c.R + rgb.Rgb[ci], c.G + rgb.Rgb[ci + 1], c.B + rgb.Rgb[ci + 2], c.N + 1, views2, vi);
                }
            }
        }
        var result = new List<ScenePoint>(cells.Count);
        foreach (var (key, c) in cells)
        {
            int support = c.Views;
            if (support < minViews)
            {
                // a neighbour seen from other Images counts: model depth from two views rarely lands in the same voxel
                for (long dx = -1; dx <= 1 && support < minViews; dx++)
                    for (long dy = -1; dy <= 1 && support < minViews; dy++)
                        for (long dz = -1; dz <= 1 && support < minViews; dz++)
                            if ((dx, dy, dz) != (0, 0, 0) && cells.TryGetValue((key.Item1 + dx, key.Item2 + dy, key.Item3 + dz), out var nb))
                                support = Math.Max(support, Math.Min(views.Count, c.Views + nb.Views - (nb.Last == c.Last ? 1 : 0)));
                if (support < minViews) continue;
            }
            result.Add(new ScenePoint(new V3(c.X / c.N, c.Y / c.N, c.Z / c.N), (byte)(c.R / c.N), (byte)(c.G / c.N), (byte)(c.B / c.N), c.Views));
        }
        return result;
    }
}
