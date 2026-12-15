using System.Reflection;
using DDU.UR10.Vision.Inference;

namespace DDU.UR10.Vision.Calibration;

/// <summary>
/// Finds the OpenCV adapter of the optional DDU-UR10-Vision package (next to the ONNX Runtime adapter) and binds it, in its
/// own load context. Nothing here references OpenCV: without the package the plugin still loads, and the calibration
/// components say which package is missing.
/// </summary>
public static class OpenCvHost
{
    const string AdapterFile = "DDU.UR10.Vision.OpenCv.dll";
    const string AdapterType = "DDU.UR10.Vision.OpenCv.CvAdapter";

    /// <summary>OpenCV's predefined dictionary numbers.</summary>
    public const int Aruco5x5_100 = 5, AprilTag36h11 = 20;

    static readonly object Gate = new();
    static bool _resolved;
    static string _status = "";
    static Func<string>? _version;
    static Func<byte[], int, int, float, float, int, (float[], int[])>? _detectBoard;
    static Func<byte[], int, (float[], int[])>? _detectMarkers;
    static Func<int, int, float, float, int, int, int, byte[]>? _boardImage;
    static Func<int, int, int, byte[]>? _markerImage;
    static Func<int, int>? _markerBits;
    static Func<float[][], float[][], int, int, int, (double, double[], double[], double[], double[])>? _calibrate;
    static Func<float[], float[], double[], double[], int, (double[], double[], bool)>? _solvePnP;
    static Func<double[], double[], double[], double[], int, (double[], double[])>? _handEye;

    /// <summary>True when the adapter was found and loaded.</summary>
    public static bool Available { get { Resolve(); return _version is not null; } }

    /// <summary>Where OpenCV was found and its version, or why it is missing.</summary>
    public static string Status { get { Resolve(); return _status; } }

    static void Resolve()
    {
        lock (Gate)
        {
            if (_resolved) return;
            _resolved = true;
            foreach (var folder in OnnxHost.SearchFolders())
            {
                string path = Path.Combine(folder, AdapterFile);
                if (!File.Exists(path)) continue;
                try
                {
                    var asm = new AdapterContext(folder, "DDU.UR10.Vision.OpenCv").LoadFromAssemblyPath(Path.GetFullPath(path));
                    var t = asm.GetType(AdapterType, throwOnError: true)!;
                    MethodInfo M(string name) => t.GetMethod(name, BindingFlags.Public | BindingFlags.Static)
                        ?? throw new MissingMethodException(AdapterType, name);
                    _detectBoard = M("DetectBoard").CreateDelegate<Func<byte[], int, int, float, float, int, (float[], int[])>>();
                    _detectMarkers = M("DetectMarkers").CreateDelegate<Func<byte[], int, (float[], int[])>>();
                    _boardImage = M("BoardImage").CreateDelegate<Func<int, int, float, float, int, int, int, byte[]>>();
                    _markerImage = M("MarkerImage").CreateDelegate<Func<int, int, int, byte[]>>();
                    _markerBits = M("MarkerBits").CreateDelegate<Func<int, int>>();
                    _calibrate = M("Calibrate").CreateDelegate<Func<float[][], float[][], int, int, int, (double, double[], double[], double[], double[])>>();
                    _solvePnP = M("SolvePnP").CreateDelegate<Func<float[], float[], double[], double[], int, (double[], double[], bool)>>();
                    _handEye = M("HandEye").CreateDelegate<Func<double[], double[], double[], double[], int, (double[], double[])>>();
                    var version = M("Version").CreateDelegate<Func<string>>();
                    _status = $"OpenCV {version()}, from {folder}";
                    _version = version;
                    return;
                }
                catch (Exception e)
                {
                    _status = $"OpenCV in {folder} could not be loaded: {e.GetBaseException().Message}";
                }
            }
            if (_status.Length == 0)
                _status = $"The optional package {OnnxHost.PackageName} (OpenCV) is not installed. Install it with the Package Manager (search DDU-UR10-Vision).";
        }
    }

    static T Need<T>(T? f) where T : class
    {
        Resolve();
        return f ?? throw new InvalidOperationException(_status);
    }

    public static string Version() => Need(_version)();

    /// <summary>ChArUco corners: pixel x, y interleaved, and the corner ids.</summary>
    public static (float[] Corners, int[] Ids) DetectBoard(byte[] encoded, int squaresX, int squaresY, float square, float marker, int dictionary) =>
        Need(_detectBoard)(encoded, squaresX, squaresY, square, marker, dictionary);

    /// <summary>Square markers: four corners each (x, y interleaved, clockwise from the printed top-left), and the ids.</summary>
    public static (float[] Corners, int[] Ids) DetectMarkers(byte[] encoded, int dictionary) => Need(_detectMarkers)(encoded, dictionary);

    public static byte[] BoardImage(int squaresX, int squaresY, float square, float marker, int dictionary, int width, int height) =>
        Need(_boardImage)(squaresX, squaresY, square, marker, dictionary, width, height);

    public static byte[] MarkerImage(int dictionary, int id, int side) => Need(_markerImage)(dictionary, id, side);

    public static int MarkerBits(int dictionary) => Need(_markerBits)(dictionary);

    public static (double Rms, double[] K, double[] D, double[] R, double[] T) Calibrate(float[][] objectPoints, float[][] imagePoints, int width, int height, int flags) =>
        Need(_calibrate)(objectPoints, imagePoints, width, height, flags);

    public static (double[] R, double[] T, bool Ok) SolvePnP(float[] objectPoints, float[] imagePoints, double[] k, double[] d, int method) =>
        Need(_solvePnP)(objectPoints, imagePoints, k, d, method);

    public static (double[] R, double[] T) HandEye(double[] rGripper2Base, double[] tGripper2Base, double[] rTarget2Cam, double[] tTarget2Cam, int method) =>
        Need(_handEye)(rGripper2Base, tGripper2Base, rTarget2Cam, tTarget2Cam, method);

    // OpenCV flag and method numbers used by the calibration.
    internal const int FixK3 = 128, SolveIterative = 0, SolveIppeSquare = 7, HandEyePark = 1;
}
