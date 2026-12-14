using System.Globalization;
using DDU.UR10.Core.Teleop;
using Eto.Drawing;
using Eto.Forms;
using Font = Eto.Drawing.Font;
using Form = Eto.Forms.Form;
using Label = Eto.Forms.Label;
using Padding = Eto.Drawing.Padding;
using Size = Eto.Drawing.Size;
using Color = Eto.Drawing.Color;
using Button = Eto.Forms.Button;
using GroupBox = Eto.Forms.GroupBox;
using TextArea = Eto.Forms.TextArea;
using Orientation = Eto.Forms.Orientation;
using HorizontalAlignment = Eto.Forms.HorizontalAlignment;
using SystemColors = Eto.Drawing.SystemColors;
using FontStyle = Eto.Drawing.FontStyle;
using BorderType = Eto.Forms.BorderType;

namespace DDU.UR10.GH.Components.Teleop;

/// <summary>
/// "UR10 + EGH live status" (teleop_spec section 6): the same rows and colours as the ROS status panel, refreshed every
/// 100 ms. Closing it only hides it; the touchpad shows it again.
/// </summary>
internal sealed class StatusPanel : Form
{
    static readonly Dictionary<TeleopComponent, StatusPanel> Open = [];

    static readonly Color Green = Color.FromArgb(0x2e, 0x7d, 0x32);
    static readonly Color Orange = Color.FromArgb(0xe6, 0x51, 0x00);
    static readonly Color Red = Color.FromArgb(0xc6, 0x28, 0x28);
    static readonly Color Grey = Color.FromArgb(0x75, 0x75, 0x75);

    readonly TeleopComponent owner;
    readonly UITimer timer;
    readonly Dictionary<string, Label> values = [];
    readonly TextArea log;
    readonly Button slower, faster;
    long lastLogT;

    StatusPanel(TeleopComponent owner)
    {
        this.owner = owner;
        Title = "UR10 + EGH live status";
        Resizable = true;
        ClientSize = new Size(1120, 610);
        Padding = new Padding(10);

        slower = new Button { Text = "Slower" };
        faster = new Button { Text = "Faster" };
        slower.Click += (_, _) => owner.Session?.StepSpeed(-1);
        faster.Click += (_, _) => owner.Session?.StepSpeed(+1);

        var left = new StackLayout { Spacing = 8, HorizontalContentAlignment = HorizontalAlignment.Stretch };
        left.Items.Add(Group("Gamepad", ["Mode", "Controller", "Speed", "Speed cap", "Dead-man (L1)", "Lock", "Arming", "Servo", "Cell limits"]));
        left.Items.Add(new StackLayout { Orientation = Orientation.Horizontal, Spacing = 6, Items = { slower, faster } });
        left.Items.Add(Group("Robot", ["Connection", "Robot mode", "Safety", "Program", "Speed scaling", "Control loop"]));
        left.Items.Add(Group("Gripper", ["Opening (inserts)", "State", "Last result"]));

        var right = new StackLayout { Spacing = 8, HorizontalContentAlignment = HorizontalAlignment.Stretch };
        right.Items.Add(Group("Control point (robot base)", ["X Y Z", "RX RY RZ", "Actual speed"]));
        right.Items.Add(Group("Joints", ["Base", "Shoulder", "Elbow", "Wrist 1", "Wrist 2", "Wrist 3"]));
        log = new TextArea { ReadOnly = true, Wrap = true, Height = 170, Font = new Font(FontFamilies.Monospace, 8) };
        right.Items.Add(new GroupBox { Text = "Messages", Content = log });

        Content = new Scrollable
        {
            Border = BorderType.None,
            Content = new TableLayout
            {
                Spacing = new Size(16, 0),
                Rows = { new TableRow(new TableCell(left, true), new TableCell(right, true)) },
            },
        };

        timer = new UITimer { Interval = 0.1 };
        timer.Elapsed += (_, _) => Refresh();
        Shown += (_, _) => timer.Start();
        Closed += (_, _) =>
        {
            timer.Stop();
            Open.Remove(owner);
            owner.Session?.SetPanel(false);
        };
        Refresh();
    }

    GroupBox Group(string title, string[] rows)
    {
        var table = new TableLayout { Spacing = new Size(10, 3) };
        foreach (string r in rows)
        {
            var value = new Label { Text = "-", Wrap = WrapMode.Word };
            values[r] = value;
            table.Rows.Add(new TableRow(new TableCell(new Label { Text = r, Width = 120 }), new TableCell(value, true)));
        }
        return new GroupBox { Text = title, Content = table, Padding = new Padding(6) };
    }

    public static void ShowFor(TeleopComponent owner)
    {
        if (Open.TryGetValue(owner, out var panel))
        {
            panel.BringToFront();
            return;
        }
        panel = new StatusPanel(owner) { Owner = Rhino.UI.RhinoEtoApp.MainWindow };
        Open[owner] = panel;
        owner.Session?.SetPanel(true);
        panel.Show();
    }

    public static void CloseFor(TeleopComponent owner)
    {
        if (Open.TryGetValue(owner, out var panel)) panel.Close();
    }

    void Set(string row, string text, Color? color = null)
    {
        var l = values[row];
        if (l.Text != text) l.Text = text;
        var c = color ?? SystemColors.ControlText;
        if (l.TextColor != c) l.TextColor = c;
    }

    void Refresh()
    {
        var c = CultureInfo.InvariantCulture;
        var s = owner.Session;
        var st = s?.Status;
        slower.Enabled = faster.Enabled = st is not null;
        if (s is null || st is null)
        {
            Set("Mode", "teleop not running (set Run to true)", Grey);
            return;
        }
        Set("Mode", st.Mode switch
        {
            TeleopMode.Sim => "simulation",
            TeleopMode.Rehearse => "simulation, real-robot rules",
            _ => $"REAL ROBOT ({st.CellName})",
        }, st.Mode == TeleopMode.Real ? Red : null);
        Set("Controller", st.PadConnected ? st.PadText + (st.BatteryPercent is int b ? $", battery {b} %" : "") : st.PadText,
            st.PadConnected ? (st.BatteryPercent is < 20 ? Orange : Green) : Orange);
        Set("Speed", string.Format(c, "{0:F0} mm/s, turning {1:F0} deg/s", st.Speed * 1000, st.TurnDegS));
        Set("Speed cap", string.Format(c, "{0:F0} mm/s ({1})", st.Cap * 1000, st.CellName));
        if (!st.DeadmanRequired) Set("Dead-man (L1)", "not needed (simulation)", Grey);
        else Set("Dead-man (L1)", st.Deadman ? "held" : "released: the arm does not move", st.Deadman ? Green : Orange);
        Set("Lock", st.Locked.Length > 0 ? $"LOCKED: {st.Locked}" : "not locked", st.Locked.Length > 0 ? Red : Green);
        if (st.Locked.Length > 0 || !st.PadConnected) Set("Arming", "Inactive", Orange);
        else if (st.WaitingForNeutral) Set("Arming", "let go of the sticks" + (st.DeadmanRequired ? ", then press L1" : ""), Orange);
        else if (st.WaitingForArm) Set("Arming", "press L1 with the sticks released", Orange);
        else Set("Arming", TeleopComponent.ShortStatus(st), st.DeadmanRequired && !st.Deadman ? Orange : Green);
        Set("Servo", ServoCore.Describe(st.Servo) + string.Format(c, " (condition {0:F0})", st.ConditionNumber),
            st.Servo == ServoStatus.Ok ? Green : Orange);
        if (st.LimitHit is null) Set("Cell limits", "off (no cell)", Grey);
        else if (st.LimitHit.Count == 0) Set("Cell limits", "clear", Green);
        else Set("Cell limits", "at: " + string.Join(", ", st.LimitHit), Orange);

        Set("Connection", st.LinkText, st.LinkState is ArmLinkState.Running ? Green : st.LinkState is ArmLinkState.Faulted ? Red : Orange);
        bool real = st.Mode == TeleopMode.Real;
        Set("Robot mode", real ? st.RobotMode : "simulated", real ? (st.RobotMode == "RUNNING" ? Green : Red) : Grey);
        Set("Safety", real ? st.SafetyMode : "simulated", real ? (st.SafetyMode == "NORMAL" ? Green : Red) : Grey);
        Set("Program", st.RobotProblem.Length > 0 ? st.RobotProblem : st.LinkState.ToString(), st.RobotProblem.Length > 0 ? Red : Green);
        Set("Speed scaling", real ? string.Format(c, "{0:F0} %", st.SpeedScaling * 100) : "-",
            !real ? Grey : st.SpeedScaling >= 0.995 ? null : Orange);
        Set("Control loop", string.Format(c, "{0:F0} Hz", st.CycleHz), st.CycleHz is > 100 or 0 ? null : Orange);

        if (st.Gripper is { } g)
        {
            Set("Opening (inserts)", double.IsFinite(g.WidthMm) ? string.Format(c, "{0:F1} mm", g.WidthMm) : "-");
            Set("State", g.Message, g.Level switch
            {
                Core.Gripper.GripperLevel.Ok => Green,
                Core.Gripper.GripperLevel.Warning => Orange,
                Core.Gripper.GripperLevel.Offline => Grey,
                _ => Red,
            });
            Set("Last result", g.LastResult.Length > 0 ? g.LastResult : "-");
        }
        else
        {
            Set("Opening (inserts)", "-", Grey);
            Set("State", "no gripper connected", Grey);
            Set("Last result", "-", Grey);
        }

        var tcp = st.Tcp;
        Set("X Y Z", string.Format(c, "{0,8:F1} {1,8:F1} {2,8:F1} mm", tcp.X * 1000, tcp.Y * 1000, tcp.Z * 1000));
        var rv = tcp.ToUrPose();
        Set("RX RY RZ", string.Format(c, "{0,8:F1} {1,8:F1} {2,8:F1} deg", rv[3] * 180 / Math.PI, rv[4] * 180 / Math.PI, rv[5] * 180 / Math.PI));
        Set("Actual speed", string.Format(c, "{0:F0} mm/s", st.TcpSpeed * 1000), st.TcpSpeed > 0.002 ? Orange : null);
        string[] names = ["Base", "Shoulder", "Elbow", "Wrist 1", "Wrist 2", "Wrist 3"];
        for (int i = 0; i < 6; i++)
        {
            double deg = st.Q[i] * 180 / Math.PI, degS = st.Qd[i] * 180 / Math.PI;
            if (Math.Abs(degS) < 0.05) degS = 0;
            Set(names[i], string.Format(c, "{0,8:F2} deg {1,7:F1} deg/s", deg, degS), Math.Abs(degS) > 0.5 ? Orange : null);
        }

        var msgs = s.RecentMessages(30);
        if (msgs.Length > 0 && msgs[^1].T != lastLogT)
        {
            lastLogT = msgs[^1].T;
            log.Text = string.Join("\n", msgs.Select(m => $"{TeleopComponent.Time(m.T)} {m.Level,-5} {m.Text}"));
            log.CaretIndex = log.Text.Length;
        }
    }
}
