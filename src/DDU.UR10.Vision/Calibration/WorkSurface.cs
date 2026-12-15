using System.Globalization;
using DDU.UR10.Core.Kinematics;
using DDU.UR10.Vision.Geometry;

namespace DDU.UR10.Vision.Calibration;

/// <summary>One AprilTag on the table: its pose in the base (OpenCV's marker frame: X right and Y up as printed, Z out
/// of the table), how many pictures saw it and how well they agree.</summary>
public sealed record SurfaceTag(int Id, Pose Pose, int Views, double ErrorPx);

/// <summary>
/// The measured work surface: AprilTags lying on the table, located in the robot base. A best-fit plane (Z up) for
/// components that take a plane, and a triangle mesh through the tag centres for the height at any point: the table
/// is not perfectly flat or level, and this is where the camera says it is.
/// </summary>
public sealed class WorkSurface
{
    public WorkSurface(IReadOnlyList<SurfaceTag> tags, double tagSize)
    {
        if (tags.Count == 0) throw new ArgumentException("No tags.");
        Tags = tags;
        TagSize = tagSize;
        var centres = tags.Select(t => t.Pose.Origin()).ToList();
        V3 up;
        if (centres.Count >= 3)
        {
            var fit = Planes.Fit(centres, out double rms);
            up = fit.AxisZ();
            Rms = rms;
        }
        else
        {
            up = tags.Select(t => t.Pose.AxisZ()).Aggregate(V3.Zero, (a, b) => a + b);
            Rms = 0;
        }
        if (up.Z < 0) up = -up;
        up = up.Unit();
        var o = Planes.Centroid(centres);
        var x = V3.UnitX - up * V3.UnitX.Dot(up);
        Plane = PoseMath.FromAxes(o, x, up.Cross(x));
        Triangles = Delaunay(centres);
    }

    public IReadOnlyList<SurfaceTag> Tags { get; }

    /// <summary>Black-square side of the tags, metres.</summary>
    public double TagSize { get; }

    /// <summary>Best-fit plane through the tag centres: origin at their centroid, Z up, X along the base X.</summary>
    public Pose Plane { get; }

    /// <summary>Root-mean-square distance of the tag centres from <see cref="Plane"/>, metres.</summary>
    public double Rms { get; }

    /// <summary>Triangles over the tag centres (indices into <see cref="Tags"/>), seen from above.</summary>
    public IReadOnlyList<(int A, int B, int C)> Triangles { get; }

    /// <summary>Height (base Z, metres) of the surface at a base X, Y: inside the tags, on the triangle mesh; outside,
    /// from the nearest point of the mesh, continued with the plane's slope.</summary>
    public double HeightAt(double x, double y)
    {
        if (Triangles.Count == 0) return PlaneZ(x, y);
        double best = double.PositiveInfinity, bx = x, by = y, bz = 0;
        foreach (var (a, b, c) in Triangles)
        {
            V3 pa = Tags[a].Pose.Origin(), pb = Tags[b].Pose.Origin(), pc = Tags[c].Pose.Origin();
            double d = (pb.Y - pc.Y) * (pa.X - pc.X) + (pc.X - pb.X) * (pa.Y - pc.Y);
            if (Math.Abs(d) < 1e-12) continue;
            double l1 = ((pb.Y - pc.Y) * (x - pc.X) + (pc.X - pb.X) * (y - pc.Y)) / d;
            double l2 = ((pc.Y - pa.Y) * (x - pc.X) + (pa.X - pc.X) * (y - pc.Y)) / d;
            double l3 = 1 - l1 - l2;
            if (l1 >= -1e-9 && l2 >= -1e-9 && l3 >= -1e-9) return l1 * pa.Z + l2 * pb.Z + l3 * pc.Z;
            foreach (var (p, q) in new[] { (pa, pb), (pb, pc), (pc, pa) })
            {
                double ex = q.X - p.X, ey = q.Y - p.Y, len = ex * ex + ey * ey;
                double t = len < 1e-18 ? 0 : Math.Clamp(((x - p.X) * ex + (y - p.Y) * ey) / len, 0, 1);
                double cx = p.X + t * ex, cy = p.Y + t * ey, dist = (x - cx) * (x - cx) + (y - cy) * (y - cy);
                if (dist < best) { best = dist; bx = cx; by = cy; bz = p.Z + t * (q.Z - p.Z); }
            }
        }
        return bz + PlaneZ(x, y) - PlaneZ(bx, by);
    }

    double PlaneZ(double x, double y)
    {
        var n = Plane.AxisZ();
        var o = Plane.Origin();
        return o.Z - (n.X * (x - o.X) + n.Y * (y - o.Y)) / n.Z;
    }

    public override string ToString() => string.Create(CultureInfo.InvariantCulture,
        $"Work Surface, {Tags.Count} tags, height {Plane.Z * 1000:0.0} mm, flatness {Rms * 1000:0.00} mm RMS");

    public string ToText() => "surf1|" + TagSize.ToString("R", CultureInfo.InvariantCulture) + "|" + string.Join(";", Tags.Select(t =>
        string.Join(",", new double[] { t.Id, t.Views, t.ErrorPx }.Concat(Rigid.ToVector(t.Pose)).Select(v => v.ToString("R", CultureInfo.InvariantCulture)))));

    public static WorkSurface? FromText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var p = text.Split('|');
        if (p.Length != 3 || p[0] != "surf1") return null;
        try
        {
            double size = double.Parse(p[1], CultureInfo.InvariantCulture);
            var tags = p[2].Split(';', StringSplitOptions.RemoveEmptyEntries).Select(s =>
            {
                var v = s.Split(',').Select(x => double.Parse(x, CultureInfo.InvariantCulture)).ToArray();
                return new SurfaceTag((int)v[0], Rigid.FromVector(v, 3), (int)v[1], v[2]);
            }).ToList();
            return tags.Count == 0 ? null : new WorkSurface(tags, size);
        }
        catch (Exception e) when (e is FormatException or IndexOutOfRangeException) { return null; }
    }

    /// <summary>Delaunay triangulation of the points' X, Y (Bowyer-Watson; a few dozen points).</summary>
    static List<(int, int, int)> Delaunay(IReadOnlyList<V3> pts)
    {
        var result = new List<(int, int, int)>();
        int n = pts.Count;
        if (n < 3) return result;
        double minX = pts.Min(p => p.X), maxX = pts.Max(p => p.X), minY = pts.Min(p => p.Y), maxY = pts.Max(p => p.Y);
        double span = Math.Max(maxX - minX, maxY - minY) * 20 + 1, cx = (minX + maxX) / 2, cy = (minY + maxY) / 2;
        var xy = pts.Select(p => (p.X, p.Y)).ToList();
        xy.Add((cx - span, cy - span)); xy.Add((cx + span, cy - span)); xy.Add((cx, cy + span));
        var tris = new List<(int A, int B, int C)> { (n, n + 1, n + 2) };
        for (int i = 0; i < n; i++)
        {
            var bad = tris.Where(t => InCircle(xy[t.A], xy[t.B], xy[t.C], xy[i])).ToList();
            var edges = new List<(int, int)>();
            foreach (var t in bad)
                foreach (var e in new[] { (t.A, t.B), (t.B, t.C), (t.C, t.A) })
                {
                    int shared = bad.Count(o => HasEdge(o, e));
                    if (shared == 1) edges.Add(e);
                }
            tris.RemoveAll(bad.Contains);
            foreach (var (a, b) in edges) tris.Add((a, b, i));
        }
        foreach (var t in tris)
            if (t.A < n && t.B < n && t.C < n)
            {
                double area = (xy[t.B].X - xy[t.A].X) * (xy[t.C].Y - xy[t.A].Y) - (xy[t.C].X - xy[t.A].X) * (xy[t.B].Y - xy[t.A].Y);
                if (Math.Abs(area) > 1e-9) result.Add(area > 0 ? (t.A, t.B, t.C) : (t.A, t.C, t.B));
            }
        return result;
    }

    static bool HasEdge((int A, int B, int C) t, (int, int) e)
    {
        var (u, v) = e;
        bool Has(int k) => t.A == k || t.B == k || t.C == k;
        return Has(u) && Has(v);
    }

    static bool InCircle((double X, double Y) a, (double X, double Y) b, (double X, double Y) c, (double X, double Y) p)
    {
        double ax = a.X - p.X, ay = a.Y - p.Y, bx = b.X - p.X, by = b.Y - p.Y, cx = c.X - p.X, cy = c.Y - p.Y;
        double det = (ax * ax + ay * ay) * (bx * cy - cx * by) - (bx * bx + by * by) * (ax * cy - cx * ay) + (cx * cx + cy * cy) * (ax * by - bx * ay);
        double orient = (b.X - a.X) * (c.Y - a.Y) - (c.X - a.X) * (b.Y - a.Y);
        return orient > 0 ? det > 0 : det < 0;
    }
}

/// <summary>A tag found in one picture: id and corner pixels (x, y interleaved, clockwise from the printed top-left).</summary>
public sealed record TagSighting(int Id, float[] Corners);

public sealed record SurfaceResult(WorkSurface? Surface, IReadOnlyList<IReadOnlyList<TagSighting>> Sightings, string Status, IReadOnlyList<string> Warnings);

/// <summary>
/// Measure Work Surface: AprilTags (36h11) seen from posed, calibrated pictures. Each tag's pose is fitted to its corners
/// in every picture that sees it (known size, known camera poses); one view gives a PnP pose, more views pin the height.
/// </summary>
public static class SurfaceMapper
{
    /// <summary>Tag corners in the tag frame, in the order the detector gives them (top-left, top-right, bottom-right,
    /// bottom-left as printed): OpenCV's marker frame, centred, X right, Y up, Z out of the tag (the order solvePnP's
    /// square method needs).</summary>
    public static V3[] TagCorners(double size)
    {
        double s = size / 2;
        return [new(-s, s, 0), new(s, s, 0), new(s, -s, 0), new(-s, -s, 0)];
    }

    public static IReadOnlyList<TagSighting> Detect(CameraImage image)
    {
        var (c, ids) = OpenCvHost.DetectMarkers(image.Frame.Jpeg, OpenCvHost.AprilTag36h11);
        return ids.Select((id, i) => new TagSighting(id, c[(8 * i)..(8 * i + 8)])).ToList();
    }

    /// <summary>A tag's pose in the base from one picture (PnP on its four corners), or null.</summary>
    public static Pose? FromOneView(CameraImage image, TagSighting tag, double size)
    {
        if (image.Camera is not Pose cam) return null;
        var info = image.InfoOrGuess;
        var obj = TagCorners(size).SelectMany(v => new[] { (float)v.X, (float)v.Y, 0f }).ToArray();
        var (r, t, ok) = OpenCvHost.SolvePnP(obj, tag.Corners, info.K, info.D, OpenCvHost.SolveIppeSquare);
        return ok ? cam * Rigid.FromVectors(r, 0, t, 0) : null;
    }

    public static SurfaceResult Measure(IReadOnlyList<CameraImage> images, double size, CancellationToken cancel = default)
    {
        var warnings = new List<string>();
        var sightings = new IReadOnlyList<TagSighting>[images.Count];
        Parallel.For(0, images.Count, new ParallelOptions { CancellationToken = cancel, MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount / 2) },
            k => sightings[k] = Detect(images[k]));
        int unposed = images.Count(i => i.Camera is null);
        if (unposed > 0) warnings.Add($"{unposed} pictures have no camera pose (connect Session and Calibration to Phone Camera) and were not used.");
        if (images.Any(i => i.Camera is not null && i.Info is null))
            warnings.Add("Some pictures have no intrinsics: connect Calibration to Phone Camera.");

        var byTag = new SortedDictionary<int, List<(CameraImage Image, TagSighting Tag)>>();
        for (int k = 0; k < images.Count; k++)
        {
            if (images[k].Camera is null) continue;
            foreach (var t in sightings[k])
            {
                if (!byTag.TryGetValue(t.Id, out var list)) byTag[t.Id] = list = [];
                list.Add((images[k], t));
            }
        }
        if (byTag.Count == 0) return new(null, sightings, $"No AprilTags (36h11) found in {images.Count} pictures.", warnings);

        var corners = TagCorners(size);
        var tags = new List<SurfaceTag>();
        foreach (var (id, obs) in byTag)
        {
            cancel.ThrowIfCancellationRequested();
            // Start from the view where the tag looks largest.
            var best = obs.OrderByDescending(o => Area(o.Tag.Corners)).First();
            if (FromOneView(best.Image, best.Tag, size) is not Pose start) continue;
            Pose pose = start;
            if (obs.Count > 1)
            {
                double[] Residuals(double[] p)
                {
                    var tp = Rigid.FromVector(p, 0);
                    var r = new double[obs.Count * 8];
                    for (int o = 0; o < obs.Count; o++)
                    {
                        var cam = obs[o].Image.Camera!.Value;
                        var info = obs[o].Image.InfoOrGuess;
                        for (int c = 0; c < 4; c++)
                        {
                            var q = cam.ApplyBack(tp.Apply(corners[c]));
                            var pr = q.Z > 1e-3 ? info.Distort(q.X / q.Z, q.Y / q.Z) : (1e4, 1e4);
                            r[8 * o + 2 * c] = pr.Item1 - obs[o].Tag.Corners[2 * c];
                            r[8 * o + 2 * c + 1] = pr.Item2 - obs[o].Tag.Corners[2 * c + 1];
                        }
                    }
                    return r;
                }
                var p1 = LeastSquares.Solve(Residuals, Rigid.ToVector(start), [1e-5, 1e-5, 1e-5, 1e-6, 1e-6, 1e-6], huber: 1.0, iterations: 30);
                pose = Rigid.FromVector(p1, 0);
            }
            tags.Add(new SurfaceTag(id, pose, obs.Count, Error(pose, obs, corners)));
        }
        if (tags.Count == 0) return new(null, sightings, "Tags were seen but none could be located.", warnings);
        var surface = new WorkSurface(tags, size);
        int single = tags.Count(t => t.Views == 1);
        if (single > 0)
            warnings.Add($"{single} tags were seen in only one picture: their height is less sure. Run the Targets to look at each tag from above.");
        var tilt = Math.Acos(Math.Clamp(surface.Plane.AxisZ().Z, -1, 1)) * 180 / Math.PI;
        string status = string.Create(CultureInfo.InvariantCulture,
            $"{tags.Count} tags in {images.Count} pictures. Table at {surface.Plane.Z * 1000:0.0} mm, tilted {tilt:0.00} degrees, " +
            $"tags {surface.Rms * 1000:0.00} mm RMS from flat (highest {tags.Max(t => t.Pose.Z) * 1000:0.0}, lowest {tags.Min(t => t.Pose.Z) * 1000:0.0} mm); " +
            $"corners fit to {Rigid.Median(tags.Select(t => t.ErrorPx)):0.00} px.");
        return new(surface, sightings, status, warnings);
    }

    static double Area(float[] c)
    {
        double a = 0;
        for (int i = 0; i < 4; i++)
        {
            int j = (i + 1) % 4;
            a += c[2 * i] * c[2 * j + 1] - c[2 * j] * c[2 * i + 1];
        }
        return Math.Abs(a) / 2;
    }

    static double Error(Pose tag, List<(CameraImage Image, TagSighting Tag)> obs, V3[] corners)
    {
        var e = new List<double>();
        foreach (var (image, t) in obs)
            for (int c = 0; c < 4; c++)
                if (image.Project(tag.Apply(corners[c])) is { } p)
                    e.Add(Math.Sqrt((p.U - t.Corners[2 * c]) * (p.U - t.Corners[2 * c]) + (p.V - t.Corners[2 * c + 1]) * (p.V - t.Corners[2 * c + 1])));
        return e.Count == 0 ? double.NaN : Math.Sqrt(e.Average(x => x * x));
    }
}
