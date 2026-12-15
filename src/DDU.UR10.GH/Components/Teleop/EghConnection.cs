using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows.Forms;
using DDU.UR10.Core.Gripper;
using DDU.UR10.Core.Teleop;
using Grasshopper.Kernel;

namespace DDU.UR10.GH.Components.Teleop;

/// <summary>
/// The TURCK address and IO-Link port, read from and saved to the cell profile (%APPDATA%\DDU_UR10\cells\&lt;cell&gt;.json,
/// gripper.turck_ip / gripper.io_link_port). One source for the live driver (EGH Gripper) and for the direct Modbus
/// export. Distinct from the robot address (robot_ip) and from the URCap daemon (127.0.0.1:40408 on the controller).
/// No connection is opened here.
/// </summary>
internal static class EghConnection
{
    internal static EghStation Load(string robot)
    {
        try
        {
            var c = Profile(robot);
            var station = new EghStation(robot, c.Gripper.TurckIp, c.Gripper.IoLinkPort);
            station.Validate();
            if (c.Gripper.TurckIp == c.RobotIp) throw new ArgumentException("TURCK and UR10 IP addresses must differ.");
            return station;
        }
        catch (Exception e) { throw new ArgumentException($"EGH settings: {e.Message}", e); }
    }

    /// <summary>A warning when this Rhino holds a live link to the TURCK: the exported program and Teleop would then
    /// drive the gripper together.</summary>
    internal static string? InUse(EghStation station) =>
        RealLinks.IsFree("turck " + station.TurckIp, Guid.Empty, out _) ? null
            : $"Teleop is connected to TURCK {station.TurckIp}. Stop it (EGH Gripper Mode Sim or Off) before running the exported program on the robot.";

    static CellConfig Profile(string robot)
    {
        string profile = RobotBinding.ProfileName(robot) ?? throw new ArgumentException("Select a DDU EGH station.");
        var cell = CellConfig.LoadByName(profile);
        if (cell.Name != profile || cell.Gripper.Type != "EGH" || cell.Gripper.OpenWidthMm != EghPlan.OpenWidthMm)
            throw new ArgumentException("This profile does not specify the DDU EGH 80 with AUB inserts.");
        return cell;
    }

    static void Check(string ip, int port) => new EghStation("", ip, port).Validate();

    internal static void Save(string path, string ip, int port)
    {
        Check(ip, port);
        var cell = CellConfig.Load(path);
        if (cell.RobotIp == ip) throw new ArgumentException("TURCK and the robot must have different IP addresses.");
        if (!RealLinks.IsFree("turck " + cell.Gripper.TurckIp, Guid.Empty, out var reason) ||
            !RealLinks.IsFree("turck " + ip, Guid.Empty, out reason) ||
            !RealLinks.IsFree("robot " + cell.RobotIp, Guid.Empty, out reason))
            throw new ArgumentException(reason);
        var json = JsonNode.Parse(File.ReadAllText(path), documentOptions: new JsonDocumentOptions
            { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip })!;
        var grip = json["gripper"]!.AsObject();
        grip["turck_ip"] = ip;
        grip["io_link_port"] = port;
        var tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        File.WriteAllText(tmp, json.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        File.Replace(tmp, path, path + ".bak");     // one backup: the profile before the last change
    }

    internal static void Edit(GH_Component component, string robot)
    {
        try
        {
            var profile = Profile(robot);
            using var form = new Form { Text = robot + " · EGH settings", Width = 395, Height = 225,
                FormBorderStyle = FormBorderStyle.FixedDialog, StartPosition = FormStartPosition.CenterScreen,
                MaximizeBox = false, MinimizeBox = false };
            var ip = new TextBox { Left = 151, Top = 18, Width = 200, Text = profile.Gripper.TurckIp };
            var port = new NumericUpDown { Left = 151, Top = 53, Width = 60, Minimum = 1, Maximum = 4,
                Value = Math.Clamp(profile.Gripper.IoLinkPort, 1, 4) };
            var save = new Button { Left = 260, Top = 138, Text = "Save", Width = 90, DialogResult = DialogResult.OK };
            var cancel = new Button { Left = 160, Top = 138, Text = "Cancel", Width = 90, DialogResult = DialogResult.Cancel };
            form.Controls.AddRange([new Label { Left = 18, Top = 21, Text = "TURCK IPv4" }, ip,
                new Label { Left = 18, Top = 56, Text = "IO-Link port" }, port,
                new Label { Left = 18, Top = 87, Width = 340, Height = 46,
                    Text = "Saved in the cell profile. Shared by EGH Gripper (Teleop) and the direct Modbus export." }, save, cancel]);
            form.AcceptButton = save;
            form.CancelButton = cancel;
            if (form.ShowDialog() != DialogResult.OK) return;
            if (profile.FilePath is null) profile.Save();   // shipped values used unsaved: write the profile first
            Save(profile.FilePath!, ip.Text.Trim(), (int)port.Value);
            if (component.OnPingDocument() is { } doc)
                foreach (var c in doc.Objects.OfType<GH_Component>().Where(c => c is EghAction or RecordTargets or RobotsGripper).ToArray())
                    c.ExpireSolution(false);
            component.ExpireSolution(true);
        }
        catch (Exception e) { MessageBox.Show(e.Message, "EGH settings", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
    }
}
