using DDU.UR10.Core.Kinematics;
using DDU.UR10.TestKit;
using DDU.UR10.Vision.Calibration;
using DDU.UR10.Vision.Geometry;
using DDU.UR10.Vision.Imaging;
using DDU.UR10.Vision.Inference;
using DDU.UR10.Vision.Perception;

namespace DDU.UR10.Vision.Tests;

/// <summary>
/// The C# pipelines against the Python references (C:\dev\ddu-ur10-models\reference, results in _work\results), on
/// Ginger's look-pose picture. They run only where the exported models are (DDU_UR10_MODEL_EXPORTS, default
/// C:\dev\ddu-ur10-models) and pass with a note elsewhere.
/// </summary>
public static class InferenceTests
{
    static string Exports => Environment.GetEnvironmentVariable("DDU_UR10_MODEL_EXPORTS") ?? @"C:\dev\ddu-ur10-models";

    static string GingerJpeg => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".phone_vision", "grasp", "reference.jpg");

    static string? Model(string id, string file)
    {
        var p = Path.Combine(Exports, id, "1", file);
        if (File.Exists(p) && File.Exists(GingerJpeg) && OnnxHost.Available) return p;
        Console.WriteLine($"    (skipped: {id}/{file}, the Ginger picture or ONNX Runtime not here)");
        return null;
    }

    static CameraImage GingerLook()
    {
        var jpeg = File.ReadAllBytes(GingerJpeg);
        var flange = GeometryTests.GingerLookTcp * Pose.Translation(0, 0, -0.1875);
        var frame = new CameraFrame
        {
            Seq = 1, Jpeg = jpeg, Width = 540, Height = 960, Arrived = 0, LagMs = 0, Sharpness = 0, HiRequest = 0, Device = "test",
        };
        var handEye = Pose.Translation(0, 0, 0.1875) * GeometryTests.GingerCameraInTcp;
        return new CameraImage { Frame = frame, Flange = flange, Camera = flange * handEye, Info = CameraInfo.GingerPhone };
    }

    [Test]
    public static void TokenizerMatchesClip()
    {
        var vocab = Path.Combine(Exports, "owlv2-base", "1", "vocab.json");
        if (!File.Exists(vocab)) { Console.WriteLine("    (skipped: no OWLv2 tokenizer files)"); return; }
        var t = new ClipTokenizer(vocab, Path.Combine(Exports, "owlv2-base", "1", "merges.txt"));
        var (ids, mask) = t.Encode("A  photo of a cat");
        Assert.Equal(9057L, t.Encode("wooden block").Ids[1], "wooden (Python reference)");
        Assert.Equal(4593L, t.Encode("wooden block").Ids[2], "block");
        long[] expected = [49406, 320, 1125, 539, 320, 2368, 49407];
        for (int i = 0; i < expected.Length; i++) Assert.Equal(expected[i], ids[i], $"token {i}");
        Assert.Equal(16, ids.Length, "length");
        Assert.Equal(7L, mask.Sum(), "mask");
        Assert.Equal(0L, ids[7], "padding is '!'");
    }

    [Test]
    public static void SegmentsTheBlock()
    {
        var enc = Model("sam21-small", "vision_encoder_fp16.onnx");
        var dec = Model("sam21-small", "prompt_encoder_mask_decoder_fp16.onnx");
        if (enc is null || dec is null) return;
        using var e = OnnxHost.Open(enc, gpu: true);
        using var d = OnnxHost.Open(dec, gpu: true);
        var image = GingerLook();
        var rgb = RgbImage.Of(image);
        var emb = Segmenter.Encode(e, image.Frame, rgb);
        var (mask, iou, obj) = Segmenter.Segment(d, emb, rgb.Width, rgb.Height, (152, 545, 322, 645), []);
        Assert.True(mask is not null, "a mask");
        int area = mask!.Pixels().Count();
        var px = mask.Pixels().ToList();
        var b = (X0: px.Min(q => q.X), Y0: px.Min(q => q.Y), X1: px.Max(q => q.X), Y1: px.Max(q => q.Y));
        Console.WriteLine($"    SAM box prompt: area {area} px (Python 9343), iou {iou:0.000}, object {obj:0.0}, bounds {b.X0:0},{b.Y0:0} to {b.X1:0},{b.Y1:0}, {e.Provider}");
        Assert.Near(9343, area, 9343 * 0.03, "mask area as in Python");
        Assert.Near(159, b.X0, 3, "left"); Assert.Near(318, b.X1, 3, "right");
        Assert.Near(552, b.Y0, 3, "top"); Assert.Near(649, b.Y1, 3, "bottom");
        var (pm, _, _) = Segmenter.Segment(d, emb, rgb.Width, rgb.Height, null, [(256, 572, 1)]);
        int parea = pm!.Pixels().Count();
        Console.WriteLine($"    SAM point prompt: area {parea} px (Python 3194)");
        Assert.Near(3194, parea, 3194 * 0.05, "point mask area as in Python");
    }

    [Test]
    public static void DepthFindsTheTable()
    {
        var path = Model("da3-metric-large", "model_fp16.onnx");
        if (path is null) return;
        using var s = OnnxHost.Open(path, gpu: true);
        var image = GingerLook();
        var rgb = RgbImage.Of(image);
        var t0 = System.Diagnostics.Stopwatch.StartNew();
        var depth = DepthEstimator.Estimate(s, rgb, image.InfoOrGuess, metric: true);
        double ms = t0.Elapsed.TotalMilliseconds;
        double centre = depth.At(266.9, 483.1, 540, 960);
        Console.WriteLine($"    DA3 metric: {depth.Width}x{depth.Height} in {ms:0} ms ({s.Provider}); at the principal point {centre:0.000} m (Python, one centre tile: 1.129)");
        Assert.Near(1.129, centre, 0.12, "metric depth near the Python result");
        var table = Pose.Translation(0, 0, -0.2355);
        var (fixedDepth, scale, pixels) = DepthEstimator.CorrectScale(depth, image, table);
        Console.WriteLine($"    scale from the table: x{scale:0.000} over {pixels} samples");
        Assert.True(pixels > 200, "enough table pixels");
        // After correction a table pixel lies on the table.
        var p = fixedDepth.PointAt(image, 450, 700);
        Assert.True(p is not null, "a point");
        Console.WriteLine($"    table pixel (450, 700) at z {p!.Value.Z * 1000:0.0} mm (table -235.5)");
        Assert.Near(-0.2355, p.Value.Z, 0.02, "table height after correction");
    }

    [Test]
    public static void FindsTheBlockByText()
    {
        var path = Model("owlv2-base", "model_fp16.onnx");
        if (path is null) return;
        using var s = OnnxHost.Open(path, gpu: true);
        var dir = Path.Combine(Exports, "owlv2-base", "1");
        var tok = new ClipTokenizer(Path.Combine(dir, "vocab.json"), Path.Combine(dir, "merges.txt"));
        var rgb = RgbImage.FromFile(GingerJpeg);
        var t0 = System.Diagnostics.Stopwatch.StartNew();
        var found = TextDetector.Detect(s, tok, rgb, ["a wooden block", "a cup"], 0.0, nms: 0.3);
        Console.WriteLine($"    OWLv2: {found.Count} found in {t0.ElapsedMilliseconds} ms ({s.Provider})");
        foreach (var f in found.Take(5))
            Console.WriteLine($"      {f.Class} {f.Score:0.00} at {f.Box.Bounds().X0:0},{f.Box.Bounds().Y0:0} to {f.Box.Bounds().X1:0},{f.Box.Bounds().Y1:0}");
        // The best box for the block lies on it (OWLv2 boxes its pieces; its scores are low for this top view).
        var best = found.Where(f => f.Class == "a wooden block").OrderByDescending(f => f.Score).First();
        var (bx0, by0, bx1, by1) = best.Box.Bounds();
        double inside = Math.Max(0, Math.Min(bx1, 322) - Math.Max(bx0, 152)) * Math.Max(0, Math.Min(by1, 645) - Math.Max(by0, 545)) / best.Box.Area;
        Assert.True(inside > 0.8, $"the best box lies on the block ({inside:0.00} inside)");
    }

    [Test]
    public static void BodyPoseMatchesPython()
    {
        var path = Model("rtmpose-body-m", "end2end.onnx");
        if (path is null) return;
        var picture = Directory.EnumerateFiles(Path.Combine(Exports, "_downloads", "rtmpose"), "output_onnxruntime.jpg", SearchOption.AllDirectories)
            .FirstOrDefault(f => f.Contains("hand", StringComparison.OrdinalIgnoreCase));
        if (picture is null) { Console.WriteLine("    (skipped: no RTMPose demo picture)"); return; }
        using var s = OnnxHost.Open(path, gpu: true);
        var rgb = RgbImage.FromFile(picture);
        var k = PoseEstimator.Run(s, rgb, (0, 0, rgb.Width, rgb.Height), PoseEstimator.Body17);
        Console.WriteLine($"    nose {k[0].X:0.0},{k[0].Y:0.0} (Python 87.9,36.2); right wrist {k[10].X:0.0},{k[10].Y:0.0} (27.1,133.3)");
        Assert.Near(87.9, k[0].X, 2, "nose x"); Assert.Near(36.2, k[0].Y, 2, "nose y");
        Assert.Near(27.1, k[10].X, 2, "wrist x"); Assert.Near(133.3, k[10].Y, 2, "wrist y");
    }
    [Test]
    public static void ObjectsMatchPython()
    {
        var path = Model("rfdetr-seg-small", "rfdetr-seg-small.onnx");
        if (path is null) return;
        var picture = Directory.EnumerateFiles(Path.Combine(Exports, "_downloads", "rtmpose"), "output_onnxruntime.jpg", SearchOption.AllDirectories)
            .FirstOrDefault(f => f.Contains("hand", StringComparison.OrdinalIgnoreCase));
        if (picture is null) { Console.WriteLine("    (skipped: no skier picture)"); return; }
        using var s = OnnxHost.Open(path, gpu: true);
        var rgb = RgbImage.FromFile(picture);
        var t0 = System.Diagnostics.Stopwatch.StartNew();
        var found = ObjectDetector.Detect(s, rgb, 0.3, Path.Combine(Exports, "rfdetr-seg-small", "1", "classes.json"));
        Console.WriteLine($"    RF-DETR: {found.Count} in {t0.ElapsedMilliseconds} ms ({s.Provider})");
        foreach (var f in found)
        {
            var (x0, y0, x1, y1) = f.Box.Bounds();
            Console.WriteLine($"      {f.Class} {f.Score:0.000} at {x0:0.0},{y0:0.0} to {x1:0.0},{y1:0.0}, mask {f.Mask?.Pixels().Count()} px");
        }
        // Python: person 0.969 at 2.0,2.6 to 215.5,339.7, mask 28302 px; skis 0.411; skis 0.327
        // Weak detections (0.3 to 0.45) move a little with the JPEG decoder (System.Drawing here, libjpeg in OpenCV).
        Assert.True(found.Count is >= 2 and <= 3, "count");
        Assert.Equal("person", found[0].Class, "first class");
        Assert.Near(0.969, found[0].Score, 0.01, "person score");
        var b = found[0].Box.Bounds();
        Assert.Near(215.5, b.X1, 2, "right"); Assert.Near(339.7, b.Y1, 2, "bottom");
        Assert.Near(28302, found[0].Mask!.Pixels().Count(), 28302 * 0.03, "mask area");
        Assert.Equal("skis", found[1].Class, "second class");
    }
    static string? Matcher(string id, string file, string work)
    {
        var p = Path.Combine(Exports, id, "1", file);
        if (File.Exists(p)) return p;
        var w = Path.Combine(Exports, "_work", "aliked_lg", work);
        return File.Exists(w) ? w : Model(id, file);
    }

    /// <summary>The picture turned by <paramref name="degrees"/> about its centre and shifted (bilinear, grey outside).</summary>
    static RgbImage Turned(RgbImage src, double degrees, double tx, double ty)
    {
        double a = degrees * Math.PI / 180, c = Math.Cos(a), s = Math.Sin(a), cx = src.Width / 2.0, cy = src.Height / 2.0;
        var o = new byte[src.Width * src.Height * 3];
        for (int y = 0; y < src.Height; y++)
            for (int x = 0; x < src.Width; x++)
            {
                // inverse map: destination (x, y) comes from source R^-1 (p - centre - t) + centre
                double dx = x - cx - tx, dy = y - cy - ty;
                double sx = c * dx + s * dy + cx, sy = -s * dx + c * dy + cy;
                int x0 = (int)Math.Floor(sx), y0 = (int)Math.Floor(sy);
                for (int ch = 0; ch < 3; ch++)
                {
                    double v = 0, wsum = 0;
                    for (int j = 0; j < 2; j++)
                        for (int i = 0; i < 2; i++)
                        {
                            int xx = x0 + i, yy = y0 + j;
                            if (xx < 0 || yy < 0 || xx >= src.Width || yy >= src.Height) continue;
                            double w = (i == 0 ? 1 - (sx - x0) : sx - x0) * (j == 0 ? 1 - (sy - y0) : sy - y0);
                            v += src.Rgb[(yy * src.Width + xx) * 3 + ch] * w; wsum += w;
                        }
                    o[(y * src.Width + x) * 3 + ch] = (byte)(wsum > 0.5 ? Math.Round(v / wsum) : 128);
                }
            }
        return new RgbImage(src.Width, src.Height, o);
    }

    [Test]
    public static void MatchesFindTheTurn()
    {
        var ex = Matcher("aliked-n16", "aliked-n16.onnx", "aliked-n16_top2048_legacy.onnx");
        var lg = Matcher("lightglue-aliked", "lightglue-aliked.onnx", "lightglue-aliked_legacy.onnx");
        if (ex is null || lg is null || !File.Exists(GingerJpeg)) return;
        // CPU only: ALIKED on DirectML hung the GPU (driver reset, 2026-12-14)
        using var e = OnnxHost.Open(ex, gpu: false);
        using var m = OnnxHost.Open(lg, gpu: false);
        var a = RgbImage.FromFile(GingerJpeg);
        var b = Turned(a, 10, 25, -15);
        var t0 = System.Diagnostics.Stopwatch.StartNew();
        var fa = FeatureMatcher.Extract(e, a);
        var fb = FeatureMatcher.Extract(e, b);
        long tex = t0.ElapsedMilliseconds;
        var pairs = FeatureMatcher.Match(m, fa, fb);
        var sim = FeatureMatcher.Similarity(pairs.Select(p => fa.Points[p.A]).ToList(), pairs.Select(p => fb.Points[p.B]).ToList(), 3);
        int agree = sim.Inliers.Count(x => x);
        // turning about the centre c then shifting by t: x' = R (x - c) + c + t
        double ang = sim.Angle * 180 / Math.PI;
        double cx = a.Width / 2.0, cy = a.Height / 2.0, r = 10 * Math.PI / 180;
        double etx = cx + 25 - (Math.Cos(r) * cx - Math.Sin(r) * cy), ety = cy - 15 - (Math.Sin(r) * cx + Math.Cos(r) * cy);
        Console.WriteLine($"    ALIKED {fa.Count}+{fb.Count} keypoints in {tex} ms, LightGlue {pairs.Count} matches in {t0.ElapsedMilliseconds - tex} ms ({e.Provider}); " +
            $"{agree} agree: turn {ang:0.00} deg (10), shift {sim.Tx:0.0}, {sim.Ty:0.0} px ({etx:0.0}, {ety:0.0}), scale {sim.Scale:0.0000}");
        Assert.True(agree >= 150, "enough matches agree");
        Assert.Near(10, ang, 0.2, "turn");
        Assert.Near(etx, sim.Tx, 2, "shift x"); Assert.Near(ety, sim.Ty, 2, "shift y");
        Assert.Near(1, sim.Scale, 0.005, "scale");
    }
    /// <summary>Ginger's table seen from another camera pose: every pixel's ray meets the table, and the table point is
    /// looked up in the real look-pose picture (a planar re-view of the real scene with the real camera model).</summary>
    static RgbImage ReView(RgbImage look, CameraImage lookImage, Pose camera, CameraInfo info, double table)
    {
        var o = new byte[info.Width * info.Height * 3];
        var plane = Pose.Translation(0, 0, table);
        for (int v = 0; v < info.Height; v++)
            for (int u = 0; u < info.Width; u++)
            {
                var ray = new Ray3(camera.Origin(), camera.Rotate(info.Ray(u, v)));
                int i = (v * info.Width + u) * 3;
                if (Planes.Intersect(ray, plane) is not V3 p || lookImage.Project(p) is not { } q
                    || q.U < 0 || q.V < 0 || q.U > look.Width - 1 || q.V > look.Height - 1) { o[i] = o[i + 1] = o[i + 2] = 128; continue; }
                int x0 = Math.Min((int)q.U, look.Width - 2), y0 = Math.Min((int)q.V, look.Height - 2);
                double fx = q.U - x0, fy = q.V - y0;
                for (int c = 0; c < 3; c++)
                {
                    double a = look.Rgb[(y0 * look.Width + x0) * 3 + c] * (1 - fx) + look.Rgb[(y0 * look.Width + x0 + 1) * 3 + c] * fx;
                    double b = look.Rgb[((y0 + 1) * look.Width + x0) * 3 + c] * (1 - fx) + look.Rgb[((y0 + 1) * look.Width + x0 + 1) * 3 + c] * fx;
                    o[i + c] = (byte)Math.Round(a * (1 - fy) + b * fy);
                }
            }
        return new RgbImage(info.Width, info.Height, o);
    }

    [Test]
    public static void CalibratesFromRenderedViews()
    {
        var ex = Matcher("aliked-n16", "aliked-n16.onnx", "aliked-n16_top2048_legacy.onnx");
        var lg = Matcher("lightglue-aliked", "lightglue-aliked.onnx", "lightglue-aliked_legacy.onnx");
        if (ex is null || lg is null || !File.Exists(GingerJpeg)) return;
        // CPU only: ALIKED on DirectML hung the GPU (driver reset, 2026-12-14)
        using var e = OnnxHost.Open(ex, gpu: false);
        using var m = OnnxHost.Open(lg, gpu: false);
        var lookImage = GingerLook();
        var look = RgbImage.Of(lookImage);
        var info = CameraInfo.GingerPhone;
        var handEye = Pose.Translation(0, 0, 0.1875) * GeometryTests.GingerCameraInTcp;
        var views = CalibrationPoses.Create(GeometryTests.GingerLookTcp, 0.02, 8 * Math.PI / 180, 12 * Math.PI / 180, 0.05);
        var flanges = views.Select(v => v.Pose * Pose.Translation(0, 0, -0.1875)).ToList();
        var t0 = System.Diagnostics.Stopwatch.StartNew();
        var pictures = flanges.Select(f => ReView(look, lookImage, f * handEye, info, -0.2355)).ToList();
        long render = t0.ElapsedMilliseconds;
        var feats = pictures.Select(p => FeatureMatcher.Extract(e, p)).ToList();
        var matches = new List<IReadOnlyList<(int I0, double X, double Y)>>();
        for (int j = 1; j < pictures.Count; j++)
            matches.Add(FeatureMatcher.Match(m, feats[0], feats[j]).Select(x => (x.A, feats[j].Points[x.B].X, feats[j].Points[x.B].Y)).ToList());
        long matched = t0.ElapsedMilliseconds;
        double diag = Math.Sqrt(540 * 540 + 960 * 960);
        var tracks = TrackBuilder.Build(feats[0].Points, matches, 0.023 * diag, 9);
        var r = ViewSolver.Solve(tracks, flanges, 540, 960);
        Console.WriteLine($"    rendered in {render} ms, matched in {matched - render} ms, solved in {t0.ElapsedMilliseconds - matched} ms; {tracks.Count} tracks");
        Console.WriteLine($"    f {r.Info.Fx:0.0} (685.4), k1 {r.Info.K1:0.0000} (-0.0093), centre {r.Info.Cx:0.0}, {r.Info.Cy:0.0} (266.9, 483.1); {r}");
        var d = (r.HandEye.Origin() - handEye.Origin()).Length * 1000;
        Console.WriteLine($"    hand-eye off by {d:0.00} mm and {r.HandEye.AngleTo(handEye) * 180 / Math.PI:0.000} deg");
        Assert.Near(685.43, r.Info.Fx, 685.43 * 0.01, "focal length");
        Assert.True(d < 3, "hand-eye position within 3 mm");
        Assert.True(r.HandEye.AngleTo(handEye) < 0.5 * Math.PI / 180, "hand-eye turn within 0.5 deg");
        Assert.True(r.MedianPx < 1.0, "median reprojection below 1 px");
    }
}
