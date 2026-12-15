using System.Globalization;
using DDU.UR10.Core.Kinematics;
using DDU.UR10.Vision.Geometry;

namespace DDU.UR10.Vision;

/// <summary>A rotated rectangle in pixels, as ROS vision_msgs/BoundingBox2D: centre, size, angle (radians, from the
/// image x axis towards y, i.e. clockwise on screen).</summary>
public readonly record struct Box2D(double Cx, double Cy, double Width, double Height, double Angle = 0)
{
    public static Box2D FromCorners(double x0, double y0, double x1, double y1) =>
        new((x0 + x1) / 2, (y0 + y1) / 2, Math.Abs(x1 - x0), Math.Abs(y1 - y0));

    /// <summary>The four corners, counter-clockwise in image coordinates starting top-left for an unrotated box.</summary>
    public (double X, double Y)[] Corners()
    {
        double c = Math.Cos(Angle), s = Math.Sin(Angle), w = Width / 2, h = Height / 2, cx = Cx, cy = Cy;
        (double, double) P(double a, double b) => (cx + a * c - b * s, cy + a * s + b * c);
        return [P(-w, -h), P(w, -h), P(w, h), P(-w, h)];
    }

    /// <summary>The axis-aligned bounds.</summary>
    public (double X0, double Y0, double X1, double Y1) Bounds()
    {
        var c = Corners();
        return (c.Min(p => p.X), c.Min(p => p.Y), c.Max(p => p.X), c.Max(p => p.Y));
    }

    public double Area => Width * Height;

    /// <summary>Intersection over union of the axis-aligned bounds.</summary>
    public double IoU(Box2D o)
    {
        var a = Bounds(); var b = o.Bounds();
        double ix = Math.Max(0, Math.Min(a.X1, b.X1) - Math.Max(a.X0, b.X0));
        double iy = Math.Max(0, Math.Min(a.Y1, b.Y1) - Math.Max(a.Y0, b.Y0));
        double i = ix * iy, u = (a.X1 - a.X0) * (a.Y1 - a.Y0) + (b.X1 - b.X0) * (b.Y1 - b.Y0) - i;
        return u > 0 ? i / u : 0;
    }
}

/// <summary>A keypoint in pixels: name (e.g. "left_wrist"), position, confidence 0 to 1.</summary>
public readonly record struct Keypoint2D(string Name, double X, double Y, double Score);

/// <summary>
/// An instance mask in pixels of the full Image: a bounding window (X0, Y0, Width, Height) and one byte per pixel
/// inside it (1 = object). Kept small by storing only the window.
/// </summary>
public sealed class Mask2D
{
    public Mask2D(int x0, int y0, int width, int height, byte[] data)
    {
        if (data.Length != width * height) throw new ArgumentException("Mask data does not match its size.");
        X0 = x0; Y0 = y0; Width = width; Height = height; Data = data;
    }

    public int X0 { get; }
    public int Y0 { get; }
    public int Width { get; }
    public int Height { get; }
    public byte[] Data { get; }

    public bool this[int x, int y]
    {
        get
        {
            x -= X0; y -= Y0;
            return x >= 0 && y >= 0 && x < Width && y < Height && Data[y * Width + x] != 0;
        }
    }

    public int Area => Data.Count(b => b != 0);

    /// <summary>Every pixel of the object, in full-image coordinates.</summary>
    public IEnumerable<(int X, int Y)> Pixels()
    {
        for (int y = 0; y < Height; y++)
            for (int x = 0; x < Width; x++)
                if (Data[y * Width + x] != 0) yield return (x + X0, y + Y0);
    }

    /// <summary>Every <paramref name="step"/>-th pixel in x and y (a sparse sample for big masks).</summary>
    public IEnumerable<(int X, int Y)> Sample(int step)
    {
        step = Math.Max(1, step);
        for (int y = 0; y < Height; y += step)
            for (int x = 0; x < Width; x += step)
                if (Data[y * Width + x] != 0) yield return (x + X0, y + Y0);
    }

    /// <summary>A full-image mask from a probability or logit map at another size: pixel (x, y) of the image samples the
    /// map bilinearly; kept where the value exceeds <paramref name="threshold"/>. The window is cut to the object.</summary>
    public static Mask2D? FromMap(float[] map, int mapWidth, int mapHeight, int imageWidth, int imageHeight, float threshold,
        (double X0, double Y0, double X1, double Y1)? mapWindow = null, (double X0, double Y0, double X1, double Y1)? only = null)
    {
        // mapWindow: the part of the image the map covers, in image pixels (default the whole image).
        // only: the part of the image to look at (default all the map covers); a detection's box with a margin, so a
        // mask over the whole picture is not scaled up pixel by pixel for every detection.
        var (wx0, wy0, wx1, wy1) = mapWindow ?? (0, 0, imageWidth, imageHeight);
        int ix0 = Math.Max(0, (int)Math.Floor(wx0)), iy0 = Math.Max(0, (int)Math.Floor(wy0));
        int ix1 = Math.Min(imageWidth, (int)Math.Ceiling(wx1)), iy1 = Math.Min(imageHeight, (int)Math.Ceiling(wy1));
        if (only is var (ox0, oy0, ox1, oy1))
        {
            ix0 = Math.Max(ix0, (int)Math.Floor(ox0)); iy0 = Math.Max(iy0, (int)Math.Floor(oy0));
            ix1 = Math.Min(ix1, (int)Math.Ceiling(ox1)); iy1 = Math.Min(iy1, (int)Math.Ceiling(oy1));
        }
        if (ix1 <= ix0 || iy1 <= iy0) return null;
        int w = ix1 - ix0, h = iy1 - iy0;
        var data = new byte[w * h];
        double sx = mapWidth / (wx1 - wx0), sy = mapHeight / (wy1 - wy0);
        // bilinear weights per column, computed once
        var cx0 = new int[w];
        var cx1 = new int[w];
        var cfx = new float[w];
        for (int x = 0; x < w; x++)
        {
            double mx = (x + ix0 + 0.5 - wx0) * sx - 0.5;
            int x0 = Math.Clamp((int)Math.Floor(mx), 0, mapWidth - 1);
            cx0[x] = x0;
            cx1[x] = Math.Min(x0 + 1, mapWidth - 1);
            cfx[x] = (float)Math.Clamp(mx - x0, 0, 1);
        }
        int minX = int.MaxValue, minY = int.MaxValue, maxX = -1, maxY = -1;
        for (int y = 0; y < h; y++)
        {
            double my = (y + iy0 + 0.5 - wy0) * sy - 0.5;
            int y0 = Math.Clamp((int)Math.Floor(my), 0, mapHeight - 1), y1 = Math.Min(y0 + 1, mapHeight - 1);
            float fy = (float)Math.Clamp(my - y0, 0, 1);
            int r0 = y0 * mapWidth, r1 = y1 * mapWidth, row = y * w;
            int first = -1, last = -1;
            for (int x = 0; x < w; x++)
            {
                float fx = cfx[x];
                float top = map[r0 + cx0[x]] + (map[r0 + cx1[x]] - map[r0 + cx0[x]]) * fx;
                float bottom = map[r1 + cx0[x]] + (map[r1 + cx1[x]] - map[r1 + cx0[x]]) * fx;
                if (top + (bottom - top) * fy > threshold)
                {
                    data[row + x] = 1;
                    if (first < 0) first = x;
                    last = x;
                }
            }
            if (first < 0) continue;
            if (first < minX) minX = first;
            if (last > maxX) maxX = last;
            if (y < minY) minY = y;
            maxY = y;
        }
        if (maxX < 0) return null;
        int cw = maxX - minX + 1, ch = maxY - minY + 1;
        var cut = new byte[cw * ch];
        for (int y = 0; y < ch; y++) Array.Copy(data, (y + minY) * w + minX, cut, y * cw, cw);
        return new Mask2D(ix0 + minX, iy0 + minY, cw, ch, cut);
    }

    /// <summary>Keeps only the largest 4-connected region.</summary>
    public Mask2D LargestRegion()
    {
        // Flood fill with an array stack: every pixel is labelled before it is pushed, so it is pushed at most once.
        int w = Width, n = Data.Length;
        var data = Data;
        var label = new int[n];
        var stack = new int[n];
        int best = 0, bestSize = 0, next = 0;
        for (int i = 0; i < n; i++)
        {
            if (data[i] == 0 || label[i] != 0) continue;
            next++;
            int size = 0, top = 0;
            label[i] = next;
            stack[top++] = i;
            while (top > 0)
            {
                int k = stack[--top];
                size++;
                int x = k % w;
                if (x > 0 && data[k - 1] != 0 && label[k - 1] == 0) { label[k - 1] = next; stack[top++] = k - 1; }
                if (x < w - 1 && data[k + 1] != 0 && label[k + 1] == 0) { label[k + 1] = next; stack[top++] = k + 1; }
                if (k >= w && data[k - w] != 0 && label[k - w] == 0) { label[k - w] = next; stack[top++] = k - w; }
                if (k + w < n && data[k + w] != 0 && label[k + w] == 0) { label[k + w] = next; stack[top++] = k + w; }
            }
            if (size > bestSize) { bestSize = size; best = next; }
        }
        if (next <= 1) return this;
        var o = new byte[n];
        for (int i = 0; i < n; i++) o[i] = (byte)(label[i] == best ? 1 : 0);
        return new Mask2D(X0, Y0, Width, Height, o);
    }

    /// <summary>The outer boundary as a closed polygon of pixel corners (Moore tracing on the largest region),
    /// simplified to at most <paramref name="maxPoints"/> points.</summary>
    public List<(double X, double Y)> Outline(int maxPoints = 200)
    {
        var region = LargestRegion();
        int w = region.Width, h = region.Height;
        bool In(int x, int y) => x >= 0 && y >= 0 && x < w && y < h && region.Data[y * w + x] != 0;
        int sx = -1, sy = -1;
        for (int y = 0; y < h && sx < 0; y++)
            for (int x = 0; x < w; x++)
                if (In(x, y)) { sx = x; sy = y; break; }
        var pts = new List<(double X, double Y)>();
        if (sx < 0) return pts;
        // Moore-neighbour tracing over pixel centres.
        int[] dx = [1, 1, 0, -1, -1, -1, 0, 1], dy = [0, 1, 1, 1, 0, -1, -1, -1];
        int cx = sx, cy = sy, dir = 7;
        int guard = 4 * (w + h) * 4 + 16;
        do
        {
            pts.Add((cx + X0, cy + Y0));
            int start = (dir + 6) % 8;
            bool moved = false;
            for (int k = 0; k < 8; k++)
            {
                int d = (start + k) % 8;
                if (In(cx + dx[d], cy + dy[d]))
                {
                    cx += dx[d]; cy += dy[d]; dir = d; moved = true;
                    break;
                }
            }
            if (!moved) break;
        } while ((cx != sx || cy != sy) && --guard > 0);
        if (pts.Count <= maxPoints) return pts;
        double step = pts.Count / (double)maxPoints;
        return Enumerable.Range(0, maxPoints).Select(i => pts[(int)(i * step)]).ToList();
    }

    /// <summary>The smallest rotated rectangle around the mask (rotating calipers on the convex hull of pixel corners).</summary>
    public Box2D MinAreaBox()
    {
        var corners = new List<(double X, double Y)>();
        var region = LargestRegion();
        for (int y = 0; y < region.Height; y++)
        {
            int first = -1, last = -1;
            for (int x = 0; x < region.Width; x++)
                if (region.Data[y * region.Width + x] != 0) { if (first < 0) first = x; last = x; }
            if (first < 0) continue;
            double y0 = y + region.Y0 - 0.5, y1 = y + region.Y0 + 0.5;
            double x0 = first + region.X0 - 0.5, x1 = last + region.X0 + 0.5;
            corners.Add((x0, y0)); corners.Add((x0, y1)); corners.Add((x1, y0)); corners.Add((x1, y1));
        }
        return Shapes.MinAreaRect(corners);
    }
}

/// <summary>2D shape helpers.</summary>
public static class Shapes
{
    public static List<(double X, double Y)> ConvexHull(IEnumerable<(double X, double Y)> points)
    {
        var p = points.Distinct().OrderBy(q => q.X).ThenBy(q => q.Y).ToList();
        if (p.Count < 3) return p;
        static double Cross((double X, double Y) o, (double X, double Y) a, (double X, double Y) b) =>
            (a.X - o.X) * (b.Y - o.Y) - (a.Y - o.Y) * (b.X - o.X);
        var hull = new List<(double X, double Y)>();
        foreach (var q in p)
        {
            while (hull.Count >= 2 && Cross(hull[^2], hull[^1], q) <= 0) hull.RemoveAt(hull.Count - 1);
            hull.Add(q);
        }
        int lower = hull.Count + 1;
        for (int i = p.Count - 2; i >= 0; i--)
        {
            while (hull.Count >= lower && Cross(hull[^2], hull[^1], p[i]) <= 0) hull.RemoveAt(hull.Count - 1);
            hull.Add(p[i]);
        }
        hull.RemoveAt(hull.Count - 1);
        return hull;
    }

    /// <summary>Smallest-area rotated rectangle; Width is the longer side, Angle in (-pi/2, pi/2].</summary>
    public static Box2D MinAreaRect(IEnumerable<(double X, double Y)> points)
    {
        var hull = ConvexHull(points);
        if (hull.Count == 0) return default;
        if (hull.Count < 3)
        {
            var a = hull[0]; var b = hull[^1];
            return new Box2D((a.X + b.X) / 2, (a.Y + b.Y) / 2, Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y)), 0,
                Math.Atan2(b.Y - a.Y, b.X - a.X));
        }
        double bestArea = double.MaxValue;
        Box2D best = default;
        for (int i = 0; i < hull.Count; i++)
        {
            var a = hull[i]; var b = hull[(i + 1) % hull.Count];
            double ang = Math.Atan2(b.Y - a.Y, b.X - a.X);
            double c = Math.Cos(ang), s = Math.Sin(ang);
            double minU = double.MaxValue, maxU = double.MinValue, minV = double.MaxValue, maxV = double.MinValue;
            foreach (var q in hull)
            {
                double u = q.X * c + q.Y * s, v = -q.X * s + q.Y * c;
                minU = Math.Min(minU, u); maxU = Math.Max(maxU, u); minV = Math.Min(minV, v); maxV = Math.Max(maxV, v);
            }
            double area = (maxU - minU) * (maxV - minV);
            if (area < bestArea)
            {
                bestArea = area;
                double mu = (minU + maxU) / 2, mv = (minV + maxV) / 2;
                double w = maxU - minU, h = maxV - minV, angle = ang;
                if (h > w) { (w, h) = (h, w); angle += Math.PI / 2; }
                while (angle > Math.PI / 2) angle -= Math.PI;
                while (angle <= -Math.PI / 2) angle += Math.PI;
                best = new Box2D(mu * c - mv * s, mu * s + mv * c, w, h, angle);
            }
        }
        return best;
    }
}

/// <summary>
/// One object found in one Image, as ROS vision_msgs/Detection2D (one hypothesis), plus an instance mask and
/// keypoints, which ROS keeps in other messages. Pixels of the source Image: origin top left, x right, y down.
/// </summary>
public sealed record Detection2D
{
    /// <summary>Class name, e.g. "cup", or the prompt text for zero-shot detection, or "person".</summary>
    public required string Class { get; init; }

    /// <summary>Class index in the model's list, or -1 for prompt text.</summary>
    public int ClassId { get; init; } = -1;

    /// <summary>Confidence 0 to 1.</summary>
    public required double Score { get; init; }

    public required Box2D Box { get; init; }

    public Mask2D? Mask { get; init; }

    public IReadOnlyList<Keypoint2D> Keypoints { get; init; } = Array.Empty<Keypoint2D>();

    /// <summary>The Image it was found in (carries the camera pose and intrinsics for the 3D components).</summary>
    public CameraImage? Image { get; init; }

    /// <summary>Which model made it, e.g. "RF-DETR Seg Small 1", or "user" for one made by hand.</summary>
    public string Model { get; init; } = "";

    /// <summary>The object's centre in pixels: the mask's centroid when there is a mask, otherwise the box centre.</summary>
    public (double X, double Y) Centre
    {
        get
        {
            if (Mask is { } m)
            {
                double sx = 0, sy = 0; long n = 0;
                foreach (var (x, y) in m.Pixels()) { sx += x; sy += y; n++; }
                if (n > 0) return (sx / n, sy / n);
            }
            return (Box.Cx, Box.Cy);
        }
    }

    public override string ToString()
    {
        string extra = (Mask is null ? "" : ", mask") + (Keypoints.Count == 0 ? "" : $", {Keypoints.Count} keypoints");
        return string.Create(CultureInfo.InvariantCulture,
            $"Detection2D {Class} {Score:0.00} at ({Box.Cx:0}, {Box.Cy:0}) {Box.Width:0}x{Box.Height:0} px{extra}");
    }
}

/// <summary>How a 3D position was obtained; every 3D result says which, so an estimate is never taken for a measurement.</summary>
public enum DepthMethod
{
    /// <summary>From a depth camera.</summary>
    Measured,
    /// <summary>The camera ray meets a known plane (the Work Plane).</summary>
    Plane,
    /// <summary>Triangulated from two or more Images taken from different arm poses.</summary>
    MultiView,
    /// <summary>From a depth model (scale error; not for grasping).</summary>
    Estimated,
}

/// <summary>One object in 3D, as ROS vision_msgs/Detection3D: class, score, pose and box size. Base frame, metres.</summary>
public sealed record Detection3D
{
    public required string Class { get; init; }

    public required double Score { get; init; }

    /// <summary>Object pose: origin at the object's centre (for an object on a plane: on the plane, at the footprint's
    /// centre), X along its longer side, Z up from the plane or towards the camera.</summary>
    public required Pose Pose { get; init; }

    /// <summary>Box size along the pose's X, Y, Z axes (Z = 0 when the height is not known).</summary>
    public required V3 Size { get; init; }

    public required DepthMethod Method { get; init; }

    /// <summary>The 2D result(s) it came from (the first one for multi-view).</summary>
    public Detection2D? Source { get; init; }

    /// <summary>Estimated position uncertainty in metres (spread of rays, plane fit or depth), NaN when unknown.</summary>
    public double Uncertainty { get; init; } = double.NaN;

    public override string ToString() => string.Create(CultureInfo.InvariantCulture,
        $"Detection3D {Class} {Score:0.00} at ({Pose.X * 1000:0.0}, {Pose.Y * 1000:0.0}, {Pose.Z * 1000:0.0}) mm, {Method.ToString().ToLowerInvariant()}");
}
