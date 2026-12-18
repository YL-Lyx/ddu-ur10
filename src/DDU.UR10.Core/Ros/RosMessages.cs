using System.Text.Json;
using System.Text.Json.Nodes;
using DDU.UR10.Core.Kinematics;

namespace DDU.UR10.Core.Ros;

/// <summary>sensor_msgs/msg/JointState as received from rosbridge (names and positions only).</summary>
public sealed record RosJointState(string[] Names, double[] Positions, double StampSeconds)
{
    /// <summary>The six UR arm joints in the plugin's order (shoulder pan … wrist 3), without a tf prefix.</summary>
    public static readonly string[] ArmJoints =
        ["shoulder_pan_joint", "shoulder_lift_joint", "elbow_joint", "wrist_1_joint", "wrist_2_joint", "wrist_3_joint"];

    public static RosJointState Parse(JsonElement msg)
    {
        string[] names = msg.GetProperty("name").EnumerateArray().Select(n => n.GetString() ?? "").ToArray();
        double[] positions = msg.GetProperty("position").EnumerateArray().Select(p => p.GetDouble()).ToArray();
        if (positions.Length != names.Length) throw new FormatException($"JointState: {names.Length} names but {positions.Length} positions");
        double stamp = 0;
        if (msg.TryGetProperty("header", out var h) && h.TryGetProperty("stamp", out var s))
            stamp = s.GetProperty("sec").GetDouble() + s.GetProperty("nanosec").GetDouble() * 1e-9;
        return new RosJointState(names, positions, stamp);
    }

    /// <summary>The arm joints in the plugin's order; false if one is missing. Matches names that end in the
    /// joint name, so a tf prefix ("ur_shoulder_pan_joint") works too.</summary>
    public bool TryGetArm(out double[] q)
    {
        q = new double[6];
        for (int j = 0; j < 6; j++)
        {
            int i = Array.FindIndex(Names, n => n == ArmJoints[j] || n.EndsWith("_" + ArmJoints[j], StringComparison.Ordinal));
            if (i < 0) return false;
            q[j] = Positions[i];
        }
        return true;
    }

    /// <summary>Position of one joint by its exact name, or null.</summary>
    public double? Get(string name)
    {
        int i = Array.IndexOf(Names, name);
        return i < 0 ? null : Positions[i];
    }
}

/// <summary>Conversions between ROS messages and the plugin's <see cref="Pose"/> (metres).</summary>
public static class RosGeometry
{
    /// <summary>
    /// UR's ROS description has two base frames: <c>base_link</c> (REP-103, used by MoveIt) and <c>base</c>
    /// (the controller's Base = pendant Base = Rhino world in this plugin). <c>base</c> is <c>base_link</c> turned by
    /// π about z. This maps a pose given in base_link to the same pose in base.
    /// </summary>
    public static Pose BaseFromBaseLink(in Pose inBaseLink) => RotZPi * inBaseLink;

    /// <summary>The inverse of <see cref="BaseFromBaseLink"/> (rotating by π twice is the identity).</summary>
    public static Pose BaseLinkFromBase(in Pose inBase) => RotZPi * inBase;

    static readonly Pose RotZPi = new(-1, 0, 0, 0, -1, 0, 0, 0, 1, 0, 0, 0);

    /// <summary>geometry_msgs/msg/Pose (position + unit quaternion) to a <see cref="Pose"/>.</summary>
    public static Pose PoseFromMsg(JsonElement pose)
    {
        var p = pose.GetProperty("position");
        var o = pose.GetProperty("orientation");
        return FromQuaternion(p.GetProperty("x").GetDouble(), p.GetProperty("y").GetDouble(), p.GetProperty("z").GetDouble(),
            o.GetProperty("x").GetDouble(), o.GetProperty("y").GetDouble(), o.GetProperty("z").GetDouble(), o.GetProperty("w").GetDouble());
    }

    /// <summary>A <see cref="Pose"/> as geometry_msgs/msg/Pose.</summary>
    public static JsonObject PoseToMsg(in Pose pose)
    {
        var (qx, qy, qz, qw) = ToQuaternion(pose);
        return new JsonObject
        {
            ["position"] = new JsonObject { ["x"] = pose.X, ["y"] = pose.Y, ["z"] = pose.Z },
            ["orientation"] = new JsonObject { ["x"] = qx, ["y"] = qy, ["z"] = qz, ["w"] = qw },
        };
    }

    public static Pose FromQuaternion(double x, double y, double z, double qx, double qy, double qz, double qw)
    {
        double n = Math.Sqrt(qx * qx + qy * qy + qz * qz + qw * qw);
        if (n < 1e-12) throw new FormatException("quaternion of length 0");
        qx /= n; qy /= n; qz /= n; qw /= n;
        return new Pose(
            1 - 2 * (qy * qy + qz * qz), 2 * (qx * qy - qz * qw), 2 * (qx * qz + qy * qw),
            2 * (qx * qy + qz * qw), 1 - 2 * (qx * qx + qz * qz), 2 * (qy * qz - qx * qw),
            2 * (qx * qz - qy * qw), 2 * (qy * qz + qx * qw), 1 - 2 * (qx * qx + qy * qy),
            x, y, z);
    }

    /// <summary>Unit quaternion (x, y, z, w) of the rotation part, with w ≥ 0.</summary>
    public static (double X, double Y, double Z, double W) ToQuaternion(in Pose p)
    {
        double x, y, z, w;
        double trace = p.R00 + p.R11 + p.R22;
        if (trace > 0)
        {
            double s = Math.Sqrt(trace + 1) * 2;
            w = 0.25 * s; x = (p.R21 - p.R12) / s; y = (p.R02 - p.R20) / s; z = (p.R10 - p.R01) / s;
        }
        else if (p.R00 > p.R11 && p.R00 > p.R22)
        {
            double s = Math.Sqrt(1 + p.R00 - p.R11 - p.R22) * 2;
            w = (p.R21 - p.R12) / s; x = 0.25 * s; y = (p.R01 + p.R10) / s; z = (p.R02 + p.R20) / s;
        }
        else if (p.R11 > p.R22)
        {
            double s = Math.Sqrt(1 + p.R11 - p.R00 - p.R22) * 2;
            w = (p.R02 - p.R20) / s; x = (p.R01 + p.R10) / s; y = 0.25 * s; z = (p.R12 + p.R21) / s;
        }
        else
        {
            double s = Math.Sqrt(1 + p.R22 - p.R00 - p.R11) * 2;
            w = (p.R10 - p.R01) / s; x = (p.R02 + p.R20) / s; y = (p.R12 + p.R21) / s; z = 0.25 * s;
        }
        if (w < 0) { x = -x; y = -y; z = -z; w = -w; }
        double n = Math.Sqrt(x * x + y * y + z * z + w * w);
        return (x / n, y / n, z / n, w / n);
    }

    /// <summary>Distance between the origins (metres) and the angle between the rotations (radians).</summary>
    public static (double Distance, double Angle) Difference(in Pose a, in Pose b)
    {
        double dx = a.X - b.X, dy = a.Y - b.Y, dz = a.Z - b.Z;
        // trace(Ra^T Rb) = 1 + 2 cos(angle)
        double t = a.R00 * b.R00 + a.R10 * b.R10 + a.R20 * b.R20
                 + a.R01 * b.R01 + a.R11 * b.R11 + a.R21 * b.R21
                 + a.R02 * b.R02 + a.R12 * b.R12 + a.R22 * b.R22;
        double c = Math.Clamp((t - 1) / 2, -1, 1);
        return (Math.Sqrt(dx * dx + dy * dy + dz * dz), Math.Acos(c));
    }
}

/// <summary>The first compute_fk request, kept for the probe and its test; components use <see cref="MoveIt"/>.</summary>
public static class MoveItRequests
{
    public const string ComputeFk = MoveIt.ComputeFk;
    public const string ComputeFkType = MoveIt.ComputeFkType;

    /// <summary>
    /// moveit_msgs/srv/GetPositionFK: poses of <paramref name="links"/> in <paramref name="frameId"/> for the given
    /// joint values. Use frame "base" for poses in the plugin's (Rhino's) base frame.
    /// </summary>
    public static JsonObject PositionFk(string frameId, IEnumerable<string> links, IReadOnlyList<string> jointNames,
        IReadOnlyList<double> positions)
    {
        if (jointNames.Count != positions.Count) throw new ArgumentException("one position per joint name");
        return new JsonObject
        {
            ["header"] = new JsonObject { ["frame_id"] = frameId },
            ["fk_link_names"] = new JsonArray(links.Select(l => (JsonNode?)JsonValue.Create(l)).ToArray()),
            ["robot_state"] = new JsonObject
            {
                ["joint_state"] = new JsonObject
                {
                    ["name"] = new JsonArray(jointNames.Select(n => (JsonNode?)JsonValue.Create(n)).ToArray()),
                    ["position"] = new JsonArray(positions.Select(p => (JsonNode?)JsonValue.Create(p)).ToArray()),
                },
            },
        };
    }

    /// <summary>
    /// The response of <see cref="PositionFk"/>: one pose per link, in the order asked. Throws
    /// <see cref="RosException"/> with MoveIt's error code when MoveIt reports a failure.
    /// </summary>
    public static Pose[] ParsePositionFk(JsonElement values)
    {
        int code = values.GetProperty("error_code").GetProperty("val").GetInt32();
        if (code != 1) throw new RosException($"compute_fk failed: MoveIt error code {code}");
        return values.GetProperty("pose_stamped").EnumerateArray()
            .Select(ps => RosGeometry.PoseFromMsg(ps.GetProperty("pose"))).ToArray();
    }
}
