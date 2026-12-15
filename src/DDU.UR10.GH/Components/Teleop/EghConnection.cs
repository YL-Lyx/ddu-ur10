using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows.Forms;
using DDU.UR10.Core.Teleop;
using Grasshopper.Kernel;

namespace DDU.UR10.GH.Components.Teleop;

// One source of truth for the live driver and exported programs. No connection is opened here.
internal static class EghConnection
{
    internal static (string Robot, string Ip, int Port) Load(string robot)
    {
        try
        {
            var c = Profile(robot);
            Check(c.Gripper.TurckIp, c.Gripper.IoLinkPort);
            if (c.Gripper.TurckIp == c.RobotIp) throw new ArgumentException("TURCK and UR10 IP addresses must differ.");
            if (!RealLinks.IsFree("turck " + c.Gripper.TurckIp, Guid.Empty, out var reason) ||
                !RealLinks.IsFree("robot " + c.RobotIp, Guid.Empty, out reason))
                throw new ArgumentException(reason);
            return (robot, c.Gripper.TurckIp, c.Gripper.IoLinkPort);
        }
        catch (Exception e) { throw new ArgumentException($"EGH settings: {e.Message}", e); }
    }

    static CellConfig Profile(string robot)
    {
        string profile = robot switch
        {
            "DDU-UR10-Ginger" => "Ginger",
            "DDU-UR10-Fred" => "Fred",
            _ => throw new ArgumentException("Select a DDU EGH station.")
        };
        var cell = CellConfig.LoadByName(profile);
        if (cell.Name != profile || cell.Gripper.Type != "EGH" || cell.Gripper.OpenWidthMm != 78)
            throw new ArgumentException("This profile does not specify the DDU EGH 80 with AUB inserts.");
        return cell;
    }

    static void Check(string ip, int port)
    {
        if (port is < 1 or > 4 || !IPAddress.TryParse(ip, out var address) ||
            address.AddressFamily != AddressFamily.InterNetwork || address.ToString() != ip ||
            IPAddress.IsLoopback(address) || address.GetAddressBytes()[0] is 0 or >= 224)
            throw new ArgumentException("Enter a TURCK unicast IPv4 address and IO-Link port 1–4.");
    }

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
        File.Replace(tmp, path, path + ".before-egh-" + Guid.NewGuid().ToString("N") + ".bak");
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
                    Text = "Shared by Teleop and SCHUNK 1.2.1 export. Recompute other open definitions and regenerate saved programs." }, save, cancel]);
            form.AcceptButton = save;
            form.CancelButton = cancel;
            if (form.ShowDialog() != DialogResult.OK) return;
            Save(profile.FilePath!, ip.Text.Trim(), (int)port.Value);
            if (component.OnPingDocument() is { } doc)
                foreach (var c in doc.Objects.OfType<GH_Component>().Where(c => c is EghAction or RecordTargets or RobotsGripper).ToArray())
                    c.ExpireSolution(false);
            component.ExpireSolution(true);
        }
        catch (Exception e) { MessageBox.Show(e.Message, "EGH settings", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
    }
}
