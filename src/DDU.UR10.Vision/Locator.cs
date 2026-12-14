using System.Globalization;
using DDU.UR10.Core.Kinematics;
using DDU.UR10.Vision.Geometry;

namespace DDU.UR10.Vision;

/// <summary>
/// Object localization: from Detection2D (pixels) to Detection3D (robot base, metres). Picks the depth source in the order
/// of COMPONENTS.md section 5.4: measured depth, then a Work Plane or several arm poses, then estimated depth.
/// </summary>
public static class Locator
{
    /// <summary>The outcome: the 3D detections, the method used and a line for the status.</summary>
    public sealed record Result(IReadOnlyList<Detection3D> Detections, DepthMethod? Method, string Status, IReadOnlyList<string> Warnings);

    /// <param name="workPlane">The table or work surface (Z up), metres; null when not known.</param>
    /// <param name="height">Object height above the Work Plane, metres: the mask is projected onto the plane raised by
    /// this much (the object's top face) and the pose sits at half that height. 0 = flat objects.</param>
    /// <param name="force">Use this method even when a better one is available (to compare).</param>
    public static Result Locate(IReadOnlyList<Detection2D> detections, Pose? workPlane, double height = 0, DepthMethod? force = null)
    {
        var warnings = new List<string>();
        var usable = detections.Where(d => d.Image?.Camera is not null).ToList();
        if (usable.Count < detections.Count)
            warnings.Add($"{detections.Count - usable.Count} detection(s) have no camera pose (connect a Session and a Hand-Eye to the camera) and were skipped.");
        if (usable.Count == 0) return new Result(Array.Empty<Detection3D>(), null, "No detection with a camera pose.", warnings);
        if (usable.Any(d => d.Image!.Info is null))
            warnings.Add("Some Images have no Camera Info: a guessed focal length was used. Connect Camera Info from Calibrate Camera.");

        var images = usable.Select(d => d.Image!).Distinct().ToList();
        bool measured = images.Any(i => i.Depth?.Measured == true);
        bool estimated = images.Any(i => i.Depth is { Measured: false });
        bool multi = images.Count >= 2 && BaselineOk(images);

        DepthMethod method = force ?? (measured ? DepthMethod.Measured
            : workPlane is not null ? DepthMethod.Plane
            : multi ? DepthMethod.MultiView
            : estimated ? DepthMethod.Estimated
            : (DepthMethod)(-1));
        if ((int)method < 0)
            return new Result(Array.Empty<Detection3D>(), null,
                "No depth: connect a Work Plane, or give detections from two or more Images taken from different arm poses, or run Estimate Depth first.",
                warnings);

        var result = new List<Detection3D>();
        switch (method)
        {
            case DepthMethod.Plane:
                if (workPlane is not Pose plane)
                    return new Result(result, method, "The plane method needs a Work Plane.", warnings);
                foreach (var d in usable)
                    if (OnPlane(d, plane, height) is { } r) result.Add(r);
                    else warnings.Add($"{d.Class}: its pixels do not meet the Work Plane (the camera looks away from it).");
                break;
            case DepthMethod.MultiView:
                if (images.Count < 2)
                    return new Result(result, method, "Multi-view needs detections from two or more Images.", warnings);
                result.AddRange(MultiView(usable, images, workPlane, warnings));
                break;
            case DepthMethod.Measured:
            case DepthMethod.Estimated:
                foreach (var d in usable)
                {
                    if (d.Image!.Depth is null) { warnings.Add($"{d.Class}: its Image has no depth."); continue; }
                    if (FromDepth(d, method) is { } r) result.Add(r);
                    else warnings.Add($"{d.Class}: no valid depth inside it.");
                }
                break;
        }
        string status = string.Create(CultureInfo.InvariantCulture,
            $"{result.Count} of {usable.Count} located, {method.ToString().ToLowerInvariant()}");
        if (method == DepthMethod.Estimated) status += " (scale error of several percent: not for grasping)";
        return new Result(result, method, status, warnings);
    }

    static bool BaselineOk(List<CameraImage> images)
    {
        var o = images.Select(i => i.Camera!.Value.Origin()).ToList();
        double most = 0;
        for (int i = 0; i < o.Count; i++)
            for (int j = i + 1; j < o.Count; j++) most = Math.Max(most, (o[i] - o[j]).Length);
        return most > 0.005;
    }

    /// <summary>Sampled pixels of the object: its mask, or the middle half of its box.</summary>
    static List<(double X, double Y)> ObjectPixels(Detection2D d, int target = 3000)
    {
        if (d.Mask is { } m)
        {
            int step = Math.Max(1, (int)Math.Sqrt(m.Area / (double)target));
            return m.Sample(step).Select(p => ((double)p.X, (double)p.Y)).ToList();
        }
        var b = d.Box with { Width = d.Box.Width / 2, Height = d.Box.Height / 2 };
        var list = new List<(double, double)>();
        for (int i = 0; i <= 20; i++)
            for (int j = 0; j <= 20; j++)
            {
                double a = (i / 20.0 - 0.5) * b.Width, c = (j / 20.0 - 0.5) * b.Height;
                double cs = Math.Cos(b.Angle), sn = Math.Sin(b.Angle);
                list.Add((b.Cx + a * cs - c * sn, b.Cy + a * sn + c * cs));
            }
        return list;
    }

    /// <summary>Boundary pixels of the object (mask outline or box corners), for the footprint size.</summary>
    static List<(double X, double Y)> OutlinePixels(Detection2D d) =>
        d.Mask is { } m ? m.Outline(400) : d.Box.Corners().ToList();

    /// <summary>One Image, the object on the Work Plane.</summary>
    public static Detection3D? OnPlane(Detection2D d, in Pose plane, double height)
    {
        var image = d.Image!;
        var raised = plane.WithOrigin(plane.Origin() + plane.AxisZ() * height);
        var footprint = new List<(double X, double Y)>();
        var pts = new List<V3>();
        foreach (var (u, v) in OutlinePixels(d))
        {
            if (image.RayAt(u, v) is not Ray3 ray || Planes.Intersect(ray, raised) is not V3 p) continue;
            var local = raised.ApplyBack(p);
            footprint.Add((local.X, local.Y));
            pts.Add(p);
        }
        var (cu, cv) = d.Centre;
        if (image.RayAt(cu, cv) is not Ray3 cray || Planes.Intersect(cray, raised) is not V3 centre) return null;
        if (footprint.Count < 3)
            return Make(d, raised, centre, 0, 0, 0, height, DepthMethod.Plane, double.NaN);
        var box = Shapes.MinAreaRect(footprint);
        var c3 = raised.Apply(new V3(box.Cx, box.Cy, 0));
        // Prefer the centroid of the mask (robust to a ragged outline) for the position, the box for the turn and size.
        return Make(d, raised, d.Mask is null ? c3 : centre, box.Angle, box.Width, box.Height, height, DepthMethod.Plane, double.NaN);
    }

    static Detection3D Make(Detection2D d, in Pose plane, V3 onTop, double angle, double length, double width, double height,
        DepthMethod method, double uncertainty)
    {
        var x = plane.AxisX() * Math.Cos(angle) + plane.AxisY() * Math.Sin(angle);
        if (x.Dot(V3.UnitX) < -1e-9) x = -x;      // one of the two equal directions, consistently
        var z = plane.AxisZ();
        var origin = onTop - z * (height / 2);
        var pose = PoseMath.FromAxes(origin, x, z.Cross(x));
        return new Detection3D
        {
            Class = d.Class,
            Score = d.Score,
            Pose = pose,
            Size = new V3(length, width, height),
            Method = method,
            Source = d,
            Uncertainty = uncertainty,
        };
    }

    /// <summary>The same objects in several Images: their centre rays are triangulated.</summary>
    static IEnumerable<Detection3D> MultiView(List<Detection2D> all, List<CameraImage> images, Pose? workPlane, List<string> warnings)
    {
        var first = images[0];
        var byImage = images.Select(i => all.Where(d => d.Image == i).ToList()).ToList();
        foreach (var d0 in byImage[0].OrderByDescending(d => d.Score))
        {
            var (u0, v0) = d0.Centre;
            var rays = new List<Ray3> { first.RayAt(u0, v0)!.Value };
            for (int k = 1; k < images.Count; k++)
            {
                Ray3? bestRay = null;
                double bestGap = 0.03;   // rays of the same object pass within 30 mm of each other
                foreach (var d in byImage[k].Where(x => x.Class == d0.Class))
                {
                    var (u, v) = d.Centre;
                    var ray = images[k].RayAt(u, v)!.Value;
                    double gap = Gap(rays[0], ray);
                    if (gap < bestGap) { bestGap = gap; bestRay = ray; }
                }
                if (bestRay is Ray3 r) rays.Add(r);
            }
            if (rays.Count < 2)
            {
                warnings.Add($"{d0.Class}: not found in a second Image.");
                continue;
            }
            if (Triangulation.Closest(rays, out double spread) is not V3 p)
            {
                warnings.Add($"{d0.Class}: the views are too similar to triangulate (move the arm further between them).");
                continue;
            }
            // Orientation and size: footprint on the horizontal plane through the point (or the Work Plane's direction).
            var level = (workPlane ?? Pose.Identity).WithOrigin(p);
            var footprint = new List<(double X, double Y)>();
            foreach (var (u, v) in OutlinePixels(d0))
                if (first.RayAt(u, v) is Ray3 ray && Planes.Intersect(ray, level) is V3 q)
                {
                    var l = level.ApplyBack(q);
                    footprint.Add((l.X, l.Y));
                }
            var box = footprint.Count >= 3 ? Shapes.MinAreaRect(footprint) : default;
            yield return Make(d0, level, p, box.Angle, box.Width, box.Height, 0, DepthMethod.MultiView, spread);
        }
    }

    static double Gap(Ray3 a, Ray3 b)
    {
        var n = a.Direction.Cross(b.Direction);
        if (n.Length < 1e-9) return (b.Origin - a.Origin - a.Direction * (b.Origin - a.Origin).Dot(a.Direction)).Length;
        return Math.Abs((b.Origin - a.Origin).Dot(n.Unit()));
    }

    /// <summary>Depth image: the object's pixels back-projected; the pose from their spread.</summary>
    static Detection3D? FromDepth(Detection2D d, DepthMethod method)
    {
        var image = d.Image!;
        var pts = new List<V3>();
        foreach (var (u, v) in ObjectPixels(d))
            if (image.Depth!.PointAt(image, u, v) is V3 p) pts.Add(p);
        if (pts.Count < 10) return null;
        // drop depth outliers (edges, background) by distance from the camera
        var cam = image.Camera!.Value;
        var dist = pts.Select(p => (p - cam.Origin()).Length).OrderBy(x => x).ToArray();
        double med = dist[dist.Length / 2];
        double mad = dist.Select(x => Math.Abs(x - med)).OrderBy(x => x).ElementAt(dist.Length / 2);
        double limit = Math.Max(3 * 1.4826 * mad, 0.005);
        pts = pts.Where(p => Math.Abs((p - cam.Origin()).Length - med) < limit).ToList();
        if (pts.Count < 10) return null;
        var surface = Planes.Fit(pts, out double rms);
        var z = surface.AxisZ();
        if (z.Dot(cam.Origin() - surface.Origin()) < 0) z = -z;   // towards the camera
        var x = surface.AxisX();
        var frame = PoseMath.FromAxes(surface.Origin(), x, z.Cross(x));
        double minX = double.MaxValue, maxX = double.MinValue, minY = double.MaxValue, maxY = double.MinValue;
        foreach (var p in pts)
        {
            var l = frame.ApplyBack(p);
            minX = Math.Min(minX, l.X); maxX = Math.Max(maxX, l.X); minY = Math.Min(minY, l.Y); maxY = Math.Max(maxY, l.Y);
        }
        var centre = frame.Apply(new V3((minX + maxX) / 2, (minY + maxY) / 2, 0));
        return new Detection3D
        {
            Class = d.Class,
            Score = d.Score,
            Pose = frame.WithOrigin(centre),
            Size = new V3(maxX - minX, maxY - minY, 0),
            Method = method,
            Source = d,
            Uncertainty = rms,
        };
    }
}
