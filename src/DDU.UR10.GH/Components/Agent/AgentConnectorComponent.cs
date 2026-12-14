using System.Drawing;
using System.Globalization;
using System.Reflection;
using System.Text;
using System.Windows.Forms;
using DDU.UR10.Core.Agent;
using DDU.UR10.GH.Components.Teleop;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Types;
using Rhino;

namespace DDU.UR10.GH.Components.Agent;

/// <summary>
/// Agent Connector: makes Rhino, this Grasshopper document and a UR Teleop session available to an AI agent (Claude
/// or Codex desktop, Claude Code, Codex CLI) as MCP tools on 127.0.0.1. The agent runs in the user's own app; the
/// plugin runs no model. Read, Edit and Robot permissions are set here by the user; no tool can change them.
/// </summary>
public sealed class AgentConnectorComponent : GH_Component
{
    static readonly Guid Id = new("3f1d6a52-8c47-4e0b-9d2a-71b5e6c0a4d9");

    bool read = true, edit, enabled;
    string robotText = "Confirm";
    TeleopHandle? teleop;
    bool directGranted, directAsked, directDeclined, asking;
    readonly object logGate = new();
    readonly List<McpCall> calls = [];
    long lastRefresh;

    public AgentConnectorComponent()
        : base("Agent Connector", "Agent",
            "Lets an AI agent in Claude or Codex (desktop or command line) use Rhino, this Grasshopper document and the robot, " +
            "through MCP on this PC only. You choose what it may do: Read, Edit (the GH document) and Robot (Off, Confirm, Direct). " +
            "Right-click to copy the setup for Claude or Codex.",
            DDU_UR10Info.Tab, "Agent")
    {
    }

    public override Guid ComponentGuid => Id;
    public override GH_Exposure Exposure => GH_Exposure.primary;
    protected override Bitmap Icon => AgentIcons.Connector;

    protected override void RegisterInputParams(GH_InputParamManager p)
    {
        p.AddBooleanParameter("Enable", "Enable", "Connect a Toggle. True: the MCP server runs on 127.0.0.1 (it only listens).", GH_ParamAccess.item, false);
        p.AddGenericParameter("Session", "Session", "Optional: UR Teleop's Session output. Without it there are no robot tools.", GH_ParamAccess.item);
        p.AddBooleanParameter("Read", "Read", "The agent may read Rhino, Grasshopper and the robot state.", GH_ParamAccess.item, true);
        p.AddBooleanParameter("Edit", "Edit", "The agent may change this Grasshopper document (each change is one undo step). " +
            "It can never change this component, UR Teleop, EGH Gripper or what is wired into them.", GH_ParamAccess.item, false);
        p.AddTextParameter("Robot", "Robot", "Off, Confirm (you approve every move in Rhino) or Direct (moves run at once; asked once, " +
            "valid until Rhino closes). Limits, speed cap and the controller stop apply in every mode.", GH_ParamAccess.item, "Confirm");
        p[1].Optional = true;
    }

    protected override void RegisterOutputParams(GH_OutputParamManager p)
    {
        p.AddTextParameter("Status", "Status", "Address, clients, permissions and the last tool call.", GH_ParamAccess.item);
        p.AddTextParameter("Log", "Log", "Recent tool calls, newest first.", GH_ParamAccess.list);
    }

    // ------------------------------------------------------------------ solve

    protected override void SolveInstance(IGH_DataAccess da)
    {
        bool enable = false;
        object? sessionIn = null;
        da.GetData(0, ref enable);
        da.GetData(1, ref sessionIn);
        da.GetData(2, ref read);
        da.GetData(3, ref edit);
        string robot = "Confirm";
        da.GetData(4, ref robot);
        robotText = robot.Trim();

        teleop = Unwrap(sessionIn);
        if (sessionIn is not null && teleop is null)
            AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, "Session: connect the Session output of UR Teleop.");
        if (!TryPermission(robotText, out var wanted))
            AddRuntimeMessage(GH_RuntimeMessageLevel.Error, $"Robot '{robotText}': use Off, Confirm or Direct.");

        // Direct is asked once, and only while it is the setting; leaving Direct forgets the answer.
        if (wanted != RobotPermission.Direct) directGranted = directAsked = directDeclined = false;
        else if (!directAsked && enable) AskDirect();

        enabled = enable;
        if (enable)
        {
            string? problem = AgentService.Acquire(this);
            if (problem is not null)
            {
                AddRuntimeMessage(GH_RuntimeMessageLevel.Error, problem);
                enabled = false;
            }
        }
        else AgentService.Release(this);

        Message = !enabled ? "Off" : Permission switch
        {
            RobotPermission.Off => "Robot off",
            RobotPermission.Direct => "Direct",
            _ => "Confirm",
        };
        da.SetData(0, StatusText(wanted));
        lock (logGate)
            da.SetDataList(1, calls.AsEnumerable().Reverse().Take(30).Select(c =>
                Args.Inv($"{c.Utc.ToLocalTime():HH:mm:ss} {c.Client}: {c.Tool} {(c.IsError ? "refused/failed" : "ok")} ({c.Milliseconds / 1000:F1} s) {OneLine(c.Summary)}")));
    }

    static string OneLine(string s)
    {
        s = s.Replace("\r", " ").Replace("\n", " ");
        while (s.Contains("  ", StringComparison.Ordinal)) s = s.Replace("  ", " ", StringComparison.Ordinal);
        return s.Length > 160 ? s[..160] + "…" : s;
    }

    static TeleopHandle? Unwrap(object? o) => o switch
    {
        GH_TeleopSession s => s.Value,
        TeleopHandle h => h,
        GH_ObjectWrapper w => Unwrap(w.Value),
        _ => null,
    };

    static bool TryPermission(string text, out RobotPermission p)
    {
        foreach (var v in Enum.GetValues<RobotPermission>())
            if (string.Equals(v.ToString(), text, StringComparison.OrdinalIgnoreCase))
            {
                p = v;
                return true;
            }
        p = RobotPermission.Off;
        return false;
    }

    /// <summary>The permission that applies now: Direct only after the user said yes in this Rhino session.</summary>
    internal RobotPermission Permission
    {
        get
        {
            if (!TryPermission(robotText, out var p)) return RobotPermission.Off;
            return p == RobotPermission.Direct && !directGranted ? RobotPermission.Confirm : p;
        }
    }

    internal bool ReadOn => enabled && read;
    internal bool EditOn => enabled && edit;
    internal TeleopHandle? Teleop => teleop;

    /// <summary>For tests: answers the Direct question instead of a person (null = show the dialog).</summary>
    internal static Func<bool>? TestDirectAnswer;

    void AskDirect()
    {
        if (TestDirectAnswer is { } test)
        {
            directAsked = true;
            directGranted = test();
            directDeclined = !directGranted;
            return;
        }
        if (asking) return;
        asking = true;
        directAsked = true;
        RhinoApp.InvokeOnUiThread((Action)(() =>
        {
            try
            {
                var answer = MessageBox.Show(
                    "Let the agent move the robot without asking?\n\n" +
                    "Valid until Rhino closes or Robot is set to something else. The cell limits, the speed cap and the " +
                    "controller stop (any button) stay on. Keep the e-stop in reach on the real robot.",
                    "Agent Connector: Direct", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2);
                directGranted = answer == DialogResult.Yes;
                directDeclined = !directGranted;
            }
            finally
            {
                asking = false;
                ExpireSolution(true);
            }
        }));
    }

    string StatusText(RobotPermission wanted)
    {
        var s = AgentService.Server;
        var sb = new StringBuilder();
        if (!enabled) sb.AppendLine("Agent Connector: off. Set Enable to true.");
        else if (!s.Running) sb.AppendLine("Agent Connector: not running: " + s.Error);
        else sb.AppendLine("Agent Connector: on, " + s.Endpoint);
        if (enabled && s.Running)
        {
            var clients = s.Clients;
            sb.AppendLine("Clients (last 5 min): " + (clients.Count == 0 ? "none yet" : string.Join(", ", clients)));
        }
        string robot = Permission.ToString();
        if (wanted == RobotPermission.Direct && !directGranted)
            robot = directDeclined ? "Confirm (Direct was declined; set Robot to Confirm and back to Direct to ask again)" : "Confirm (waiting for your answer about Direct)";
        sb.AppendLine($"Permissions: Read {(read ? "on" : "off")}, Edit {(edit ? "on" : "off")}, Robot {robot}");
        var session = teleop?.Session;
        sb.AppendLine("Robot: " + (teleop is null ? "no UR Teleop wired to Session" : session is null ? "UR Teleop is off" :
            $"UR Teleop {session.Mode}, cell {session.Cell?.Name ?? "-"}"));
        McpCall? last;
        lock (logGate) last = calls.Count > 0 ? calls[^1] : null;
        if (last is not null)
            sb.AppendLine(Args.Inv($"Last call: {last.Utc.ToLocalTime():HH:mm:ss} {last.Tool}: {OneLine(last.Summary)}"));
        sb.Append("Setup: right-click > Copy setup for Claude Desktop / Codex / Claude Code.");
        return sb.ToString();
    }

    internal void OnCall(McpCall call)
    {
        lock (logGate)
        {
            calls.Add(call);
            if (calls.Count > 200) calls.RemoveRange(0, calls.Count - 200);
        }
        long now = Environment.TickCount64;
        if (now - Interlocked.Read(ref lastRefresh) < 200) return;
        Interlocked.Exchange(ref lastRefresh, now);
        RhinoApp.InvokeOnUiThread((Action)(() =>
        {
            var doc = OnPingDocument();
            if (doc is not null && doc.Enabled && !Locked) doc.ScheduleSolution(150, _ => ExpireSolution(false));
        }));
    }

    // ------------------------------------------------------------------ menu

    protected override void AppendAdditionalComponentMenuItems(ToolStripDropDown menu)
    {
        base.AppendAdditionalComponentMenuItems(menu);
        Menu_AppendItem(menu, "Copy setup for Claude Desktop", (_, _) => Copy(ClaudeDesktopSetup()));
        Menu_AppendItem(menu, "Copy setup for Codex", (_, _) => Copy(CodexSetup()));
        Menu_AppendItem(menu, "Copy setup for Claude Code", (_, _) => Copy(ClaudeCodeSetup()));
        Menu_AppendSeparator(menu);
        Menu_AppendItem(menu, "New token (clients keep working through the relay)", (_, _) => AgentService.RenewToken());
        Menu_AppendItem(menu, "Open the agent folder", (_, _) =>
        {
            Directory.CreateDirectory(AgentConnectorFile.Folder);
            System.Diagnostics.Process.Start("explorer.exe", AgentConnectorFile.Folder);
        });
    }

    internal static string RelayPath =>
        Path.Combine(Path.GetDirectoryName(typeof(AgentConnectorComponent).Assembly.Location) ?? "", "DDU.UR10.AgentRelay.exe");

    internal static string ClaudeDesktopSetup() =>
        "Claude Desktop: Settings > Developer > Edit Config, add to claude_desktop_config.json, then restart Claude:\n\n" +
        "{\n  \"mcpServers\": {\n    \"ddu-ur10\": {\n      \"command\": " + JsonString(RelayPath) + "\n    }\n  }\n}\n";

    internal static string CodexSetup() =>
        "Codex (app and CLI): add to %USERPROFILE%\\.codex\\config.toml, then restart Codex:\n\n" +
        "[mcp_servers.ddu-ur10]\ncommand = '" + RelayPath + "'\ntool_timeout_sec = 400\n";

    internal static string ClaudeCodeSetup() =>
        "Claude Code: run once in a terminal:\n\nclaude mcp add --scope user ddu-ur10 -- \"" + RelayPath + "\"\n";

    static string JsonString(string s) => System.Text.Json.JsonSerializer.Serialize(s);

    void Copy(string text)
    {
        try
        {
            Clipboard.SetText(text);
            RhinoApp.WriteLine("Agent Connector: setup copied to the clipboard.");
        }
        catch (Exception e)
        {
            MessageBox.Show(text, "Agent Connector setup (copy failed: " + e.Message + ")");
        }
    }

    // ------------------------------------------------------------------ lifetime

    public override void RemovedFromDocument(GH_Document document)
    {
        AgentService.Release(this);
        base.RemovedFromDocument(document);
    }

    public override void DocumentContextChanged(GH_Document document, GH_DocumentContext context)
    {
        // Like UR Teleop: no server while the document is not the active one; it starts again when it is.
        if (context is GH_DocumentContext.Close or GH_DocumentContext.Unloaded) AgentService.Release(this);
        if (context is GH_DocumentContext.Close) directGranted = directAsked = directDeclined = false;
        if (context is GH_DocumentContext.Loaded && enabled) document.ScheduleSolution(50, _ => ExpireSolution(false));
        base.DocumentContextChanged(document, context);
    }
}

/// <summary>One MCP server per Rhino, owned by one Agent Connector at a time.</summary>
internal static class AgentService
{
    static readonly object Gate = new();
    static McpServer? server;
    static AgentConnectorComponent? owner;
    static IDisposable? registration;

    internal const string Instructions =
        "This server is Rhino 8 + Grasshopper with the DDU UR10 plugin (a UR10 robot 'Ginger' or 'Fred' with a SCHUNK EGH " +
        "gripper, driven by UR Teleop in Sim, Rehearse or Real). The user set what you may do in the Agent Connector: " +
        "read tools, edit tools for the Grasshopper document, and robot tools with the permission Off, Confirm (the user " +
        "approves each move in Rhino) or Direct. You cannot change these permissions; do not try to work around a refusal, " +
        "ask the user instead. Call robot_state before moving. Robot coordinates are the robot base frame in mm (Rhino " +
        "world for the DDU robots); poses are [x, y, z mm, rx, ry, rz rad] like the pendant, or planes. Moves keep the cell " +
        "limits and the session's speed cap, and any controller button stops them; each result says where the arm ended. " +
        "After a protective stop or e-stop only the user resets the robot. Edit tools change the user's definition, one " +
        "undo step each; say what you changed. Rhino geometry is in document units.";

    public static McpServer Server
    {
        get
        {
            lock (Gate) return server ??= Build();
        }
    }

    static McpServer Build()
    {
        string version = typeof(AgentService).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0";
        var s = new McpServer("ddu-ur10", version.Split('+')[0], Instructions);
        var ctx = new AgentContext
        {
            Document = () => Owner?.OnPingDocument(),
            Teleop = () => Owner?.Teleop,
            Permission = () => Owner?.Permission ?? RobotPermission.Off,
        };
        AgentDocumentTools.Register(s, ctx);
        AgentRobotTools.Register(s, ctx);
        s.GroupBlocked = group =>
        {
            var o = Owner;
            if (o is null) return "The Agent Connector is off.";
            return group switch
            {
                "read" when !o.ReadOn => "Read is off in the Agent Connector. Only the user can change that, in Grasshopper.",
                "edit" when !o.EditOn => "Edit is off in the Agent Connector. Only the user can change that, in Grasshopper.",
                "robot" when o.Permission == RobotPermission.Off => "Robot tools are Off in the Agent Connector. Only the user can change that, in Grasshopper.",
                _ => null,
            };
        };
        s.Called += c => Owner?.OnCall(c);
        return s;
    }

    static AgentConnectorComponent? Owner
    {
        get { lock (Gate) return owner; }
    }

    /// <summary>Starts the server for this component; an error text if another connector owns it or no port is free.</summary>
    public static string? Acquire(AgentConnectorComponent c)
    {
        lock (Gate)
        {
            if (owner is not null && !ReferenceEquals(owner, c))
            {
                string where = owner.OnPingDocument()?.DisplayName ?? "another document";
                return $"Another Agent Connector ({where}) already runs the server. Disable that one first.";
            }
            var s = server ??= Build();
            if (!s.Running)
            {
                s.Token = AgentConnectorFile.Token();
                if (!s.Start(AgentConnectorFile.FirstPort, AgentConnectorFile.LastPort)) return "Agent Connector: " + s.Error;
                try { AgentConnectorFile.Write(s.Port, s.Token); }
                catch (Exception e) { RhinoApp.WriteLine("Agent Connector: could not write connector.json: " + e.Message); }
                registration ??= PluginLifetime.Register(s);
            }
            owner = c;
            return null;
        }
    }

    public static void Release(AgentConnectorComponent c)
    {
        McpServer? stop = null;
        lock (Gate)
        {
            if (!ReferenceEquals(owner, c)) return;
            owner = null;
            stop = server;
        }
        try
        {
            c.Teleop?.Session?.AgentStop("the Agent Connector was switched off");
        }
        catch (Exception) { }
        stop?.Stop();
    }

    public static void RenewToken()
    {
        lock (Gate)
        {
            var s = server;
            string token = AgentConnectorFile.Token(renew: true);
            if (s is not null)
            {
                s.Token = token;
                if (s.Running) AgentConnectorFile.Write(s.Port, token);
            }
            else AgentConnectorFile.Write(AgentConnectorFile.FirstPort, token);
        }
        RhinoApp.WriteLine("Agent Connector: new token written. The relay picks it up; HTTP clients need the new token.");
    }
}
