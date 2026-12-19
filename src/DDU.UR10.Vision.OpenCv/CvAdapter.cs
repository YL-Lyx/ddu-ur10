using OpenCvSharp;
using OpenCvSharp.Aruco;

namespace DDU.UR10.Vision.OpenCv;

/// <summary>
/// The OpenCV calls of the calibration, with only framework types in the signatures (DDU.UR10.Vision binds them to
/// delegates across load contexts). Pictures come in as encoded bytes (JPEG or PNG), decoded grey without EXIF
/// rotation, as the rest of the plugin reads them, or already decoded (macOS, see OpenCvHost.Picture). Dictionaries are OpenCV's predefined dictionary numbers.
/// </summary>
public static class CvAdapter
{
    public static string Version() => Cv2.GetVersionString();

    static Mat Grey(byte[] encoded)
    {
        if (encoded.AsSpan().StartsWith("GREY"u8))
        {
            int w = BitConverter.ToInt32(encoded, 4), h = BitConverter.ToInt32(encoded, 8);
            var grey = new Mat(h, w, MatType.CV_8UC1);
            for (int y = 0; y < h; y++) System.Runtime.InteropServices.Marshal.Copy(encoded, 12 + y * w, grey.Ptr(y), w);
            return grey;
        }
        var m = Cv2.ImDecode(encoded, ImreadModes.Grayscale | ImreadModes.IgnoreOrientation);
        if (m.Empty()) throw new ArgumentException("The picture could not be decoded.");
        return m;
    }

    static Dictionary Dict(int dictionary) => CvAruco.GetPredefinedDictionary((PredefinedDictionaryType)dictionary);

    /// <summary>ChArUco corners in a picture: pixel x, y per corner (interleaved) and the corner ids.</summary>
    public static (float[] Corners, int[] Ids) DetectBoard(byte[] encoded, int squaresX, int squaresY, float squareLength,
        float markerLength, int dictionary)
    {
        using var grey = Grey(encoded);
        using var dict = Dict(dictionary);
        using var board = new CharucoBoard(squaresX, squaresY, squareLength, markerLength, dict);
        using var detector = new CharucoDetector(board);
        detector.DetectBoard(grey, out Point2f[] corners, out int[] ids, out _, out _);
        if (corners is null || ids is null || corners.Length == 0) return ([], []);
        var flat = new float[corners.Length * 2];
        for (int i = 0; i < corners.Length; i++) { flat[2 * i] = corners[i].X; flat[2 * i + 1] = corners[i].Y; }
        return (flat, ids);
    }

    /// <summary>Square markers (AprilTag or ArUco) in a picture: four corners per marker (x, y interleaved, clockwise
    /// from the marker's top-left as printed) and the ids.</summary>
    public static (float[] Corners, int[] Ids) DetectMarkers(byte[] encoded, int dictionary)
    {
        using var grey = Grey(encoded);
        using var dict = Dict(dictionary);
        var p = new DetectorParameters { CornerRefinementMethod = CornerRefineMethod.Subpix, CornerRefinementWinSize = 5 };
        using var detector = new ArucoDetector(dict, p, new RefineParameters());
        detector.DetectMarkers(grey, out Point2f[][] corners, out int[] ids, out _);
        if (corners is null || ids is null) return ([], []);
        var flat = new float[ids.Length * 8];
        for (int i = 0; i < ids.Length; i++)
            for (int c = 0; c < 4; c++) { flat[8 * i + 2 * c] = corners[i][c].X; flat[8 * i + 2 * c + 1] = corners[i][c].Y; }
        return (flat, ids);
    }

    /// <summary>The ChArUco board as a grey picture, row by row, <paramref name="width"/> x <paramref name="height"/>, no margin.</summary>
    public static byte[] BoardImage(int squaresX, int squaresY, float squareLength, float markerLength, int dictionary, int width, int height)
    {
        using var dict = Dict(dictionary);
        using var board = new CharucoBoard(squaresX, squaresY, squareLength, markerLength, dict);
        using var img = new Mat();
        board.GenerateImage(new Size(width, height), img, 0, 1);
        return Bytes(img);
    }

    /// <summary>One marker with a one-bit black border, as a grey picture <paramref name="side"/> pixels square.</summary>
    public static byte[] MarkerImage(int dictionary, int id, int side)
    {
        using var dict = Dict(dictionary);
        using var img = new Mat();
        dict.GenerateImageMarker(id, side, img, 1);
        return Bytes(img);
    }

    /// <summary>Data bits across one marker of the dictionary (without the border).</summary>
    public static int MarkerBits(int dictionary)
    {
        using var dict = Dict(dictionary);
        return dict.MarkerSize;
    }

    static byte[] Bytes(Mat img)
    {
        var data = new byte[img.Rows * img.Cols];
        for (int y = 0; y < img.Rows; y++)
            for (int x = 0; x < img.Cols; x++) data[y * img.Cols + x] = img.At<byte>(y, x);
        return data;
    }

    /// <summary>
    /// OpenCV calibrateCamera. <paramref name="objectPoints"/>: x, y, z per point for each view; <paramref name="imagePoints"/>:
    /// x, y per point. Returns the RMS reprojection error, K (row-major 3 x 3), the five distortion coefficients and the
    /// board pose in each camera (rotation vector, translation; three numbers per view each).
    /// </summary>
    public static (double Rms, double[] K, double[] D, double[] R, double[] T) Calibrate(float[][] objectPoints, float[][] imagePoints,
        int width, int height, int flags)
    {
        var obj = objectPoints.Select(v => Enumerable.Range(0, v.Length / 3).Select(i => new Point3f(v[3 * i], v[3 * i + 1], v[3 * i + 2]))).ToArray();
        var img = imagePoints.Select(v => Enumerable.Range(0, v.Length / 2).Select(i => new Point2f(v[2 * i], v[2 * i + 1]))).ToArray();
        var k = new double[3, 3];
        var d = new double[5];
        double rms = Cv2.CalibrateCamera(obj, img, new Size(width, height), k, d, out Vec3d[] rv, out Vec3d[] tv, (CalibrationFlags)flags,
            new TermCriteria(CriteriaTypes.Count | CriteriaTypes.Eps, 100, 1e-9));
        return (rms, [k[0, 0], k[0, 1], k[0, 2], k[1, 0], k[1, 1], k[1, 2], k[2, 0], k[2, 1], k[2, 2]], d,
            rv.SelectMany(v => new[] { v.Item0, v.Item1, v.Item2 }).ToArray(),
            tv.SelectMany(v => new[] { v.Item0, v.Item1, v.Item2 }).ToArray());
    }

    /// <summary>OpenCV solvePnP: the object's pose in the camera (rotation vector, translation).</summary>
    public static (double[] R, double[] T, bool Ok) SolvePnP(float[] objectPoints, float[] imagePoints, double[] k, double[] d, int method)
    {
        var obj = Enumerable.Range(0, objectPoints.Length / 3).Select(i => new Point3f(objectPoints[3 * i], objectPoints[3 * i + 1], objectPoints[3 * i + 2]));
        var img = Enumerable.Range(0, imagePoints.Length / 2).Select(i => new Point2f(imagePoints[2 * i], imagePoints[2 * i + 1]));
        var km = new double[3, 3] { { k[0], k[1], k[2] }, { k[3], k[4], k[5] }, { k[6], k[7], k[8] } };
        double[] rv = new double[3], tv = new double[3];
        try { Cv2.SolvePnP(obj, img, km, d, ref rv, ref tv, false, (SolvePnPMethod)method); }
        catch (OpenCVException) { return (rv, tv, false); }
        return (rv, tv, true);
    }

    /// <summary>
    /// OpenCV calibrateHandEye (eye in hand). Rotations as row-major 3 x 3 (nine numbers per view), translations three
    /// per view: the gripper (flange) in the base, and the target in the camera. Returns the camera in the gripper.
    /// </summary>
    public static (double[] R, double[] T) HandEye(double[] rGripper2Base, double[] tGripper2Base, double[] rTarget2Cam, double[] tTarget2Cam, int method)
    {
        int n = tGripper2Base.Length / 3;
        Mat[] Rs(double[] r) => Enumerable.Range(0, n).Select(i => Mat.FromPixelData(3, 3, MatType.CV_64FC1, r.Skip(9 * i).Take(9).ToArray())).ToArray();
        Mat[] Ts(double[] t) => Enumerable.Range(0, n).Select(i => Mat.FromPixelData(3, 1, MatType.CV_64FC1, t.Skip(3 * i).Take(3).ToArray())).ToArray();
        var rg = Rs(rGripper2Base); var tg = Ts(tGripper2Base); var rt = Rs(rTarget2Cam); var tt = Ts(tTarget2Cam);
        using var r = new Mat();
        using var t = new Mat();
        try
        {
            Cv2.CalibrateHandEye(rg, tg, rt, tt, r, t, (HandEyeCalibrationMethod)method);
            var rr = new double[9];
            for (int i = 0; i < 9; i++) rr[i] = r.At<double>(i / 3, i % 3);
            return (rr, [t.At<double>(0), t.At<double>(1), t.At<double>(2)]);
        }
        finally
        {
            foreach (var m in rg.Concat(tg).Concat(rt).Concat(tt)) m.Dispose();
        }
    }
}
