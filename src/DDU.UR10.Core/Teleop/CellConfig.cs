using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DDU.UR10.Core.Teleop;

/// <summary>An axis-aligned box in the pendant base frame, millimetres.</summary>
public sealed class BoxMm
{
    public string Name { get; set; } = "";
    /// <summary>[x_min, y_min, z_min, x_max, y_max, z_max]</summary>
    public double[]? Box { get; set; }
    /// <summary>Vertical cylinder [x, y, z_min, z_max, radius]; limits use its bounding box.</summary>
    public double[]? Cylinder { get; set; }

    /// <summary>The box in metres (a cylinder as its bounding box).</summary>
    public (V3 Lo, V3 Hi) ToMetres()
    {
        if (Box is { Length: 6 } b)
            return (new V3(b[0], b[1], b[2]) / 1000, new V3(b[3], b[4], b[5]) / 1000);
        if (Cylinder is { Length: 5 } c)
            return (new V3(c[0] - c[4], c[1] - c[4], c[2]) / 1000, new V3(c[0] + c[4], c[1] + c[4], c[3]) / 1000);
        throw new InvalidDataException($"Object '{Name}' needs a 6-number box or a 5-number cylinder.");
    }
}

public sealed class KeepOutMm
{
    public string Name { get; set; } = "";
    public double[] XMm { get; set; } = [];
    public double[] YMm { get; set; } = [];
    public double[] ZMm { get; set; } = [];
    /// <summary>Checked points that must stay out (names from <see cref="ArmPoints.Names"/>); default the TCP.</summary>
    public string[] Points { get; set; } = ["tcp"];
}

/// <summary>The limits from the cell's safety file (ur_cell safety.yaml for Ginger). Null in the cell = simulation rules.</summary>
public sealed class SafetyLimits
{
    public double MarginMm { get; set; } = 30;
    public double[] WorkspaceXMm { get; set; } = [-1100, 1100];
    public double[] WorkspaceYMm { get; set; } = [-1100, 1100];
    public double[] WorkspaceZMm { get; set; } = [-50, 1300];
    public KeepOutMm[] KeepOut { get; set; } = [];
    public double MaxTiltDeg { get; set; } = 30;
    public double[][] JointLimitsDeg { get; set; } = [];
}

public sealed class SpeedSettings
{
    public double CapMps { get; set; } = 0.25;
    public double SlowMps { get; set; } = 0.05;
    public double NormalMps { get; set; } = 0.15;
    /// <summary>Joint speed for home and backing out in real-like modes (rad/s).</summary>
    public double JointRps { get; set; } = 0.25;
}

public sealed class GripperSettings
{
    /// <summary>"EGH" or "none".</summary>
    public string Type { get; set; } = "EGH";
    public string TurckIp { get; set; } = "";
    public int IoLinkPort { get; set; } = 1;
    public double OpenWidthMm { get; set; } = 78;
}

/// <summary>
/// One robot cell (DESIGN.md section 4): %APPDATA%\DDU_UR10\cells\&lt;name&gt;.json, UTF-8, read and written with
/// System.Text.Json (part of .NET, nothing shipped). Lengths in mm, angles in degrees, as on the pendant.
/// </summary>
public sealed class CellConfig
{
    public const int CurrentFormat = 1;

    public int Format { get; set; } = CurrentFormat;
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    public string RobotIp { get; set; } = "";
    /// <summary>Expected robot, e.g. "UR10 CB3". Real mode is refused if the controller reports something else.</summary>
    public string RobotModel { get; set; } = "UR10 CB3";
    /// <summary>Flange to TCP along the flange z (the pendant TCP; 187.5 mm for the EGH with the AUB fingers).</summary>
    public double TcpZMm { get; set; } = 187.5;
    public double[] HomeDeg { get; set; } = [0, -90, 90, -90, -90, 0];
    public SpeedSettings Speeds { get; set; } = new();
    public SafetyLimits? Limits { get; set; }
    public BoxMm[] Objects { get; set; } = [];
    public GripperSettings Gripper { get; set; } = new();
    /// <summary>Set once the user confirmed on the first real connection that these limits describe the cell.</summary>
    public bool ConfirmedByUser { get; set; }
    public string ConfirmedAtUtc { get; set; } = "";

    [JsonIgnore] public string? FilePath { get; set; }

    public double[] HomeRad => HomeDeg.Select(d => d * Math.PI / 180).ToArray();

    static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        WriteIndented = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>%APPDATA%\DDU_UR10\cells. Tests point DDU_UR10_CELLS at a scratch folder so they never touch the
    /// user's profiles.</summary>
    public static string CellsFolder =>
        Environment.GetEnvironmentVariable("DDU_UR10_CELLS") is { Length: > 0 } test
            ? test
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "DDU_UR10", "cells");

    /// <summary>The cells folder as users know it, for descriptions.</summary>
    public static string CellsFolderText =>
        OperatingSystem.IsMacOS() ? "~/Library/Application Support/DDU_UR10/cells" : @"%APPDATA%\DDU_UR10\cells";

    public string ToJson() => JsonSerializer.Serialize(this, Json);

    public static CellConfig FromJson(string json)
    {
        var c = JsonSerializer.Deserialize<CellConfig>(json, Json) ?? throw new InvalidDataException("Empty cell file.");
        c.Validate();
        return c;
    }

    public static CellConfig Load(string path)
    {
        var c = FromJson(File.ReadAllText(path, Encoding.UTF8));
        c.FilePath = path;
        return c;
    }

    public void Save(string? path = null)
    {
        path ??= FilePath ?? Path.Combine(CellsFolder, SafeFileName(Name) + ".json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string tmp = path + ".tmp";
        File.WriteAllText(tmp, ToJson(), new UTF8Encoding(false));
        File.Move(tmp, path, overwrite: true);
        FilePath = path;
    }

    static string SafeFileName(string name)
    {
        var bad = Path.GetInvalidFileNameChars();
        var s = new string(name.Select(ch => bad.Contains(ch) ? '_' : ch).ToArray()).Trim();
        return s.Length == 0 ? "cell" : s;
    }

    /// <summary>Throws InvalidDataException with an English message when a value is missing or impossible.</summary>
    public void Validate()
    {
        if (Format > CurrentFormat)
            throw new InvalidDataException($"Cell file format {Format} is newer than this plugin understands ({CurrentFormat}). Update the plugin.");
        if (HomeDeg is not { Length: 6 }) throw new InvalidDataException("home_deg needs 6 joint angles.");
        if (!(TcpZMm is >= 0 and < 500)) throw new InvalidDataException("tcp_z_mm must be between 0 and 500.");
        if (!(Speeds.SlowMps > 0 && Speeds.NormalMps > 0 && Speeds.CapMps > 0 && Speeds.JointRps > 0))
            throw new InvalidDataException("speeds must be positive.");
        if (Speeds.CapMps > 0.35 + 1e-9) throw new InvalidDataException("speeds.cap_mps above 0.35 m/s is not offered.");
        foreach (var o in Objects) o.ToMetres();
        if (Limits is { } l)
        {
            if (l.JointLimitsDeg is not { Length: 6 } || l.JointLimitsDeg.Any(j => j is not { Length: 2 } || j[0] >= j[1]))
                throw new InvalidDataException("limits.joint_limits_deg needs 6 [min, max] pairs.");
            foreach (var r in new[] { l.WorkspaceXMm, l.WorkspaceYMm, l.WorkspaceZMm })
                if (r is not { Length: 2 } || r[0] >= r[1]) throw new InvalidDataException("workspace ranges need [min, max].");
            foreach (var k in l.KeepOut)
            {
                if (k.XMm is not { Length: 2 } || k.YMm is not { Length: 2 } || k.ZMm is not { Length: 2 })
                    throw new InvalidDataException($"keep_out '{k.Name}' needs x_mm, y_mm, z_mm ranges.");
                foreach (var p in k.Points)
                    if (Array.IndexOf(ArmPoints.Names, p) < 0) throw new InvalidDataException($"keep_out '{k.Name}': unknown point '{p}'.");
            }
        }
    }

    /// <summary>
    /// Ginger (DDU, UR10 CB3 + SCHUNK EGH 80): limits copied from ur_cell config/safety.yaml, home from
    /// data/taught_poses_real.yaml, objects from real/config/ginger_cell.yaml (Rhino model), all as of 2026-12-14.
    /// </summary>
    public static CellConfig Ginger() => new()
    {
        Name = "Ginger",
        Description = "DDU UR10 CB3 'Ginger' with SCHUNK EGH 80 (AUB fingers). Limits from ur_cell safety.yaml, objects from the Rhino model 'DDU_Robotic Environment.3dm', home taught 2026-10-28.",
        RobotIp = "192.168.1.101",
        RobotModel = "UR10 CB3",
        TcpZMm = 187.5,
        HomeDeg = [78.459, -74.593, 98.024, -113.442, -90.006, -191.535],
        Speeds = new SpeedSettings { CapMps = 0.25, SlowMps = 0.05, NormalMps = 0.15, JointRps = 0.25 },
        Limits = new SafetyLimits
        {
            MarginMm = 30,
            WorkspaceXMm = [-1100, 1100],
            WorkspaceYMm = [-1100, 1100],
            WorkspaceZMm = [-50, 1300],
            KeepOut =
            [
                new KeepOutMm { Name = "base_column", XMm = [-260, 260], YMm = [-260, 260], ZMm = [-100, 1400], Points = ["tcp", "flange", "wrist2", "wrist3"] },
            ],
            MaxTiltDeg = 30,
            JointLimitsDeg = [[-350, 350], [-350, 350], [-350, 350], [-350, 350], [-350, 350], [-270, 270]],
        },
        Objects =
        [
            new BoxMm { Name = "floor", Box = [-3000, -3000, -730, 5000, 600, -710] },
            new BoxMm { Name = "column", Box = [-60, -60, -610, 60, 60, 0] },
            new BoxMm { Name = "plate", Box = [-720, -660, -616, 720, 660, -608] },
            new BoxMm { Name = "frame", Box = [-500, -500, -666, 500, 500, -616] },
            new BoxMm { Name = "foot_1", Cylinder = [475, 475, -710, -671.4, 48] },
            new BoxMm { Name = "foot_2", Cylinder = [-475, 475, -710, -671.4, 48] },
            new BoxMm { Name = "foot_3", Cylinder = [-475, -475, -710, -671.4, 48] },
            new BoxMm { Name = "foot_4", Cylinder = [475, -475, -710, -671.4, 48] },
            new BoxMm { Name = "mdf_box", Box = [610, -600, -710, 1110, 400, -310] },
            new BoxMm { Name = "fred_column", Box = [1650, -60, -610, 1770, 60, 0] },
            new BoxMm { Name = "fred_plate", Box = [990, -660, -616, 2430, 660, -608] },
            new BoxMm { Name = "wall", Box = [-2060, 600, -711, 4590, 800, 1819] },
        ],
        Gripper = new GripperSettings { Type = "EGH", TurckIp = "192.168.1.252", IoLinkPort = 1, OpenWidthMm = 78 },
    };

    /// <summary>A plain simulation cell: no robot IP, no limits file, upright-safe home of the ROS sim.</summary>
    public static CellConfig Simulation() => new()
    {
        Name = "Simulation",
        Description = "Simulation only: no robot address, no cell limits.",
        HomeDeg = [0, -89.954, 89.954, -89.954, -89.954, 0],   // ROS sim HOME [0, -1.57, 1.57, -1.57, -1.57, 0] rad
        Gripper = new GripperSettings { Type = "none" },
    };

    /// <summary>The cell shipped with the plugin under this name (only Ginger), or null.</summary>
    public static CellConfig? Shipped(string name) =>
        string.Equals(name, "Ginger", StringComparison.OrdinalIgnoreCase) ? Ginger() : null;

    /// <summary>Writes the shipped example cells into the cells folder if they are not there yet. Never overwrites.</summary>
    public static void EnsureExamples() => EnsureExample("Ginger");

    /// <summary>Writes the shipped cell <paramref name="name"/> into the cells folder if it is not there yet. Never
    /// overwrites; a folder that cannot be written is left as it is.</summary>
    static void EnsureExample(string name)
    {
        if (Shipped(name) is not { } cell) return;
        try
        {
            string path = Path.Combine(CellsFolder, cell.Name + ".json");
            if (File.Exists(path)) return;
            Directory.CreateDirectory(CellsFolder);
            cell.Save(path);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    /// <summary>
    /// The cell <paramref name="name"/> from the cells folder. A shipped cell (Ginger) that is not there yet is written
    /// there first, so a new PC needs no setup; if the folder cannot be written, the shipped values are used unsaved
    /// (<see cref="FilePath"/> null). Null when there is neither a file nor a shipped cell of that name.
    /// </summary>
    public static CellConfig? Find(string name)
    {
        string path = Path.Combine(CellsFolder, name + ".json");
        if (!File.Exists(path)) EnsureExample(name);
        return File.Exists(path) ? Load(path) : Shipped(name);
    }

    /// <summary>Names of the cell files in the cells folder.</summary>
    public static string[] ListCells()
    {
        try
        {
            return Directory.Exists(CellsFolder)
                ? Directory.GetFiles(CellsFolder, "*.json").Select(Path.GetFileNameWithoutExtension).OfType<string>().Order().ToArray()
                : [];
        }
        catch (IOException) { return []; }
    }

    /// <summary>Loads a cell by name from the cells folder (a shipped cell is created there first, see
    /// <see cref="Find"/>), or by full path.</summary>
    public static CellConfig LoadByName(string nameOrPath)
    {
        if (nameOrPath.EndsWith(".json", StringComparison.OrdinalIgnoreCase) && Path.IsPathRooted(nameOrPath))
        {
            if (!File.Exists(nameOrPath)) throw new FileNotFoundException($"No cell file '{nameOrPath}'.");
            return Load(nameOrPath);
        }
        return Find(nameOrPath)
            ?? throw new FileNotFoundException($"No cell file '{Path.Combine(CellsFolder, nameOrPath + ".json")}'.");
    }
}
