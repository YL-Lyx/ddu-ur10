using System.Diagnostics;
using System.Drawing;
using System.Reflection;
using System.Text;
using System.Windows.Forms;
using DDU.UR10.Core.Agent;
using DDU.UR10.Core.Os;
using DDU.UR10.GH.Components.Teleop;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Special;
using Grasshopper.Kernel.Types;
using GH_IO.Serialization;
using Microsoft.Win32;
using Rhino;

namespace DDU.UR10.GH.Components.Agent;

/// <summary>What the agent may do, set by the user with the Access list. Each level includes the ones above it.</summary>
internal enum AccessLevel { Read, Edit, RobotConfirm, RobotDirect }

/// <summary>
/// Agent Connector: makes Rhino, this Grasshopper document and the UR Teleop in it available to an AI agent (Claude
/// or Codex, desktop or command line) as MCP tools on 127.0.0.1. The agent runs in the user's own app; the plugin
/// runs no model. Placed on the canvas it starts at once with Access Read; Ctrl+E (Disable) switches it off.
/// </summary>
public sealed class AgentConnectorComponent : GH_Component
{
    static readonly Guid Id = new("c4b1e2f0-5a3d-4e8b-9f61-2d7a0b9c3e15");

    /// <summary>The Access list's items, in order.</summary>
    internal static readonly string[] Levels = ["Read", "Edit", "Robot (confirm)", "Robot (direct)"];

    AccessLevel level = AccessLevel.Read;
    TeleopHandle? teleop;
    string teleopSource = "";
    bool running;
    /// <summary>Ctrl+E state as <see cref="AgentService"/> sees it; read and written only under its lock.</summary>
    internal bool SwitchedOff;
    bool directGranted, directAsked, directDeclined, asking;
    bool fromFile;
    GH_Document? watched;
    readonly object logGate = new();
    readonly List<McpCall> calls = [];
    long lastRefresh;

    public AgentConnectorComponent()
        : base("Agent Connector", "Agent",
            "Lets an AI agent in Claude or Codex use Rhino, this Grasshopper document and the robot, on this computer only. " +
            "Right-click > Connect Claude Desktop, Codex or Claude Code (once). Access sets what the agent may do. " +
            OsShell.Shortcut("E") + " (Disable) switches it off.",
            DDU_UR10Info.Tab, "Agent")
    {
    }

    public override Guid ComponentGuid => Id;
    public override GH_Exposure Exposure => GH_Exposure.primary;
    protected override Bitmap Icon => AgentIcons.Connector;

    protected override void RegisterInputParams(GH_InputParamManager p)
    {
        p.AddTextParameter("Access", "Access",
            "Read: the agent looks at Rhino, Grasshopper and the robot. Edit: it may also change this Grasshopper document " +
            "(" + OsShell.Shortcut("Z") + " undoes). Robot (confirm): it may also move the robot; you approve every move in Rhino. Robot (direct): " +
            "moves run at once (asked once, until Rhino closes). Cell limits, speed cap and the controller stop always apply.",
            GH_ParamAccess.item, "Read");
        p.AddGenericParameter("Session", "Session",
            "Optional: UR Teleop's Session. Without a wire the connector uses the UR Teleop in this document.", GH_ParamAccess.item);
        p[0].Optional = true;
        p[1].Optional = true;
    }

    protected override void RegisterOutputParams(GH_OutputParamManager p)
    {
        p.AddTextParameter("Status", "Status", "Address, connected apps, access, robot and the last tool call.", GH_ParamAccess.item);
        p.AddTextParameter("Log", "Log", "Recent tool calls, newest first.", GH_ParamAccess.list);
    }

    // ------------------------------------------------------------------ solve

    protected override void SolveInstance(IGH_DataAccess da)
    {
        string text = "Read";
        da.GetData(0, ref text);
        if (!TryLevel(text, out var wanted))
        {
            AddRuntimeMessage(GH_RuntimeMessageLevel.Error, $"Access '{text}': use {string.Join(", ", Levels)}.");
            wanted = AccessLevel.Read;
        }
        level = wanted;

        object? sessionIn = null;
        da.GetData(1, ref sessionIn);
        FindTeleop(sessionIn);

        // Direct is asked once, and only while it is the setting; any other level forgets the answer.
        if (level != AccessLevel.RobotDirect) directGranted = directAsked = directDeclined = false;
        else if (!directAsked) AskDirect();

        string? problem = AgentService.Acquire(this);
        running = problem is null;
        if (problem is not null) AddRuntimeMessage(GH_RuntimeMessageLevel.Error, problem);

        Message = !running ? "Off" : Effective switch
        {
            AccessLevel.Read => "Read",
            AccessLevel.Edit => "Edit",
            AccessLevel.RobotConfirm => "Robot · confirm",
            _ => "Robot · direct",
        };
        da.SetData(0, StatusText());
        lock (logGate)
            da.SetDataList(1, calls.AsEnumerable().Reverse().Take(30).Select(c =>
                Args.Inv($"{c.Utc.ToLocalTime():HH:mm:ss} {c.Client}: {c.Tool} {(c.IsError ? "refused/failed" : "ok")} ({c.Milliseconds / 1000:F1} s) {OneLine(c.Summary)}")));
    }

    internal static bool TryLevel(string? text, out AccessLevel level)
    {
        string t = (text ?? "").Trim().ToLowerInvariant().Replace("(", " ").Replace(")", " ").Replace(":", " ").Replace("·", " ");
        t = string.Join(' ', t.Split(' ', StringSplitOptions.RemoveEmptyEntries));
        (level, bool ok) = t switch
        {
            "read" => (AccessLevel.Read, true),
            "edit" => (AccessLevel.Edit, true),
            "robot confirm" or "robot" or "confirm" => (AccessLevel.RobotConfirm, true),
            "robot direct" or "direct" => (AccessLevel.RobotDirect, true),
            _ => (AccessLevel.Read, false),
        };
        return ok;
    }

    /// <summary>The wired session, else the only UR Teleop in this document.</summary>
    void FindTeleop(object? sessionIn)
    {
        teleop = null;
        if (Params.Input[1].SourceCount > 0)
        {
            teleop = Unwrap(sessionIn);
            teleopSource = teleop is null ? "the Session wire carries no UR Teleop session" : "wired";
            if (sessionIn is not null && teleop is null)
                AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, "Session: connect the Session output of UR Teleop.");
            return;
        }
        var all = OnPingDocument()?.Objects.OfType<TeleopComponent>().ToList() ?? [];
        switch (all.Count)
        {
            case 0:
                teleopSource = "no UR Teleop in this document";
                break;
            case 1:
                teleop = all[0].Handle;
                teleopSource = "found in this document";
                break;
            default:
                teleopSource = $"{all.Count} UR Teleop in this document: wire the Session of the one to use";
                AddRuntimeMessage(GH_RuntimeMessageLevel.Remark, "Several UR Teleop: wire the Session of the one the agent may use.");
                break;
        }
    }

    static TeleopHandle? Unwrap(object? o) => o switch
    {
        GH_TeleopSession s => s.Value,
        TeleopHandle h => h,
        GH_ObjectWrapper w => Unwrap(w.Value),
        _ => null,
    };

    /// <summary>The level in force: Robot (direct) works as Robot (confirm) until the user said yes to Direct.</summary>
    AccessLevel Effective => level == AccessLevel.RobotDirect && !directGranted ? AccessLevel.RobotConfirm : level;

    internal RobotPermission Permission => Effective switch
    {
        AccessLevel.RobotDirect => RobotPermission.Direct,
        AccessLevel.RobotConfirm => RobotPermission.Confirm,
        _ => RobotPermission.Off,
    };

    internal string AccessText => Levels[(int)Effective];
    internal bool ReadOn => running;
    internal bool EditOn => running && Effective >= AccessLevel.Edit;
    internal TeleopHandle? Teleop => teleop;

    static string OneLine(string s)
    {
        s = s.Replace("\r", " ").Replace("\n", " ");
        while (s.Contains("  ", StringComparison.Ordinal)) s = s.Replace("  ", " ", StringComparison.Ordinal);
        return s.Length > 160 ? s[..160] + "…" : s;
    }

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
                    "Valid until Rhino closes or Access is set to something else. The cell limits, the speed cap and the " +
                    "controller stop (any button) stay on. Keep the e-stop in reach on the real robot.",
                    "Agent Connector: Robot (direct)", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2);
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

    string StatusText()
    {
        var s = AgentService.Server;
        var sb = new StringBuilder();
        if (!running || !s.Running) sb.AppendLine("Agent Connector: not running" + (s.Error is { } e ? ": " + e : ""));
        else sb.AppendLine("Agent Connector: on, " + s.Endpoint);
        var clients = s.Running ? s.Clients : [];
        sb.AppendLine(clients.Count == 0
            ? "Apps: none yet. Right-click > Connect Claude Desktop, Codex or Claude Code (once per PC)."
            : "Apps (last 5 min): " + string.Join(", ", clients));
        string access = Effective switch
        {
            AccessLevel.Read => "Read: looks at Rhino, Grasshopper and the robot",
            AccessLevel.Edit => $"Edit: may also change this Grasshopper document ({OsShell.Shortcut("Z")} undoes)",
            AccessLevel.RobotConfirm => "Robot (confirm): may also move the robot; you approve each move",
            _ => "Robot (direct): may also move the robot without asking",
        };
        if (level == AccessLevel.RobotDirect && !directGranted)
            access += directDeclined ? " (Direct was declined; choose another level and Direct again to be asked again)"
                                     : " (waiting for your answer about Direct)";
        sb.AppendLine("Access: " + access);
        var session = teleop?.Session;
        sb.AppendLine("Robot: " + (teleop is null ? teleopSource : session is null ? $"UR Teleop is off ({teleopSource})" :
            $"UR Teleop {session.Mode}, cell {session.Cell?.Name ?? "-"} ({teleopSource})"));
        McpCall? last;
        lock (logGate) last = calls.Count > 0 ? calls[^1] : null;
        if (last is not null) sb.AppendLine(Args.Inv($"Last call: {last.Utc.ToLocalTime():HH:mm:ss} {last.Tool}: {OneLine(last.Summary)}"));
        sb.Append("Off: " + OsShell.Shortcut("E") + " (Disable).");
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

    // ------------------------------------------------------------------ Access list, placed with the component

    public override bool Read(GH_IReader reader)
    {
        fromFile = true;   // opened or pasted: its wires come from the file
        return base.Read(reader);
    }

    public override void AddedToDocument(GH_Document document)
    {
        base.AddedToDocument(document);
        Watch(document);
        if (fromFile) return;
        document.ScheduleSolution(5, d =>
        {
            if (Params.Input[0].SourceCount > 0 || OnPingDocument() != d) return;
            var list = CreateAccessList(d, this);
            d.UndoUtil.RecordAddObjectEvent("Access list", list);
            ExpireSolution(false);
        });
    }

    /// <summary>The Access value list, left of the Access input and wired to it; Read selected.</summary>
    internal static GH_ValueList CreateAccessList(GH_Document doc, AgentConnectorComponent c)
    {
        var list = new GH_ValueList { NickName = "Access", ListMode = GH_ValueListMode.DropDown };
        list.ListItems.Clear();
        foreach (string s in Levels) list.ListItems.Add(new GH_ValueListItem(s, "\"" + s + "\""));
        list.SelectItem(0);
        list.CreateAttributes();
        doc.AddObject(list, false);
        list.Attributes.ExpireLayout();
        list.Attributes.PerformLayout();
        c.Attributes.ExpireLayout();
        c.Attributes.PerformLayout();
        var grip = c.Params.Input[0].Attributes.InputGrip;
        var size = list.Attributes.Bounds.Size;
        list.Attributes.Pivot = new PointF(grip.X - 30 - size.Width, grip.Y - size.Height / 2);
        list.Attributes.ExpireLayout();
        list.Attributes.PerformLayout();
        c.Params.Input[0].AddSource(list);
        return list;
    }

    /// <summary>A UR Teleop added or deleted: look again (only matters without a Session wire).</summary>
    void Watch(GH_Document? doc)
    {
        if (ReferenceEquals(watched, doc)) return;
        if (watched is not null)
        {
            watched.ObjectsAdded -= OnObjectsChanged;
            watched.ObjectsDeleted -= OnObjectsChanged;
        }
        watched = doc;
        if (doc is not null)
        {
            doc.ObjectsAdded += OnObjectsChanged;
            doc.ObjectsDeleted += OnObjectsChanged;
        }
    }

    void OnObjectsChanged(object sender, EventArgs e)
    {
        IEnumerable<IGH_DocumentObject> objects = e is GH_DocObjectEventArgs a ? a.Objects : [];
        if (Params.Input[1].SourceCount > 0 || !objects.Any(o => o is TeleopComponent)) return;
        OnPingDocument()?.ScheduleSolution(10, _ => ExpireSolution(false));
    }

    // ------------------------------------------------------------------ on and off

    /// <summary>Ctrl+E (Disable): the server stops; Enable starts it again.</summary>
    public override bool Locked
    {
        get => base.Locked;
        set
        {
            base.Locked = value;
            AgentService.SwitchOff(this, value);
            if (value)
            {
                AgentService.Release(this);
                running = false;
                Message = "Off";
            }
        }
    }

    public override void RemovedFromDocument(GH_Document document)
    {
        AgentService.Release(this);
        Watch(null);
        base.RemovedFromDocument(document);
    }

    public override void DocumentContextChanged(GH_Document document, GH_DocumentContext context)
    {
        // Like UR Teleop: no server while the document is not the active one; it starts again when it is.
        if (context is GH_DocumentContext.Close or GH_DocumentContext.Unloaded) AgentService.Release(this);
        if (context is GH_DocumentContext.Close)
        {
            directGranted = directAsked = directDeclined = false;
            Watch(null);
        }
        if (context is GH_DocumentContext.Loaded && !Locked) document.ScheduleSolution(50, _ => ExpireSolution(false));
        base.DocumentContextChanged(document, context);
    }

    // ------------------------------------------------------------------ connect the apps

    protected override void AppendAdditionalComponentMenuItems(ToolStripDropDown menu)
    {
        base.AppendAdditionalComponentMenuItems(menu);
        Menu_AppendItem(menu, "Connect Claude Desktop…", (_, _) => AgentConnect.ClaudeDesktop());
        Menu_AppendItem(menu, "Connect Codex…", (_, _) => AgentConnect.Codex());
        Menu_AppendItem(menu, "Connect Claude Code…", (_, _) => AgentConnect.ClaudeCode());
        Menu_AppendSeparator(menu);
        Menu_AppendItem(menu, "Manual setup (copy)", (_, _) => AgentConnect.Manual());
        Menu_AppendItem(menu, "New token", (_, _) => AgentService.RenewToken());
        Menu_AppendItem(menu, "Open the agent folder", (_, _) => OsShell.OpenFolder(AgentConnectorFile.Folder));
    }
}

/// <summary>Connects Claude Desktop, Codex and Claude Code once per computer; each step says what it changes first.</summary>
internal static class AgentConnect
{
    internal static string PluginFolder => Path.GetDirectoryName(typeof(AgentConnect).Assembly.Location) ?? "";

    static string Version =>
        typeof(AgentConnect).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.1.0";

    internal static string McpbPath => Path.Combine(AgentConnectorFile.Folder, "ddu-ur10.mcpb");

    static string? Relay()
    {
        string? relay = AgentSetup.InstallRelay(PluginFolder);
        if (relay is null)
            MessageBox.Show("The relay (DDU.UR10.AgentRelay) is missing next to the plugin. Reinstall the DDU-UR10 package.",
                "Agent Connector", MessageBoxButtons.OK, MessageBoxIcon.Error);
        return relay;
    }

    /// <summary>Hands the extension to Claude; false when no program takes .mcpb files.</summary>
    static bool OpenInClaude(string file)
    {
        try
        {
            if (!OperatingSystem.IsWindows()) return OsShell.OpenOnMac(file);
            if (!Opens(".mcpb")) return false;
            Process.Start(new ProcessStartInfo(file) { UseShellExecute = true });
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    static bool Opens(string extension)
    {
        try
        {
            using var key = Registry.ClassesRoot.OpenSubKey(extension);
            return key?.GetValue(null) is string s && s.Length > 0;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>Builds the Claude Desktop extension and hands it to Claude, which asks the user to install it.</summary>
    public static void ClaudeDesktop()
    {
        try
        {
            AgentSetup.BuildMcpb(PluginFolder, Version, McpbPath);
        }
        catch (Exception e)
        {
            MessageBox.Show("Could not build the Claude extension: " + e.Message, "Agent Connector", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }
        if (OpenInClaude(McpbPath))
        {
            RhinoApp.WriteLine("Agent Connector: Claude opens the extension. Click Install there.");
            return;
        }
        try { Clipboard.SetText(McpbPath); } catch (Exception) { }
        OsShell.ShowFile(McpbPath);
        MessageBox.Show(
            (OperatingSystem.IsMacOS()
                ? "The Claude extension is ready (selected in the Finder window).\n\n" +
                  "In Claude Desktop: Settings > Extensions. Drag the file from the Finder window onto that page.\n\n"
                : "The Claude extension is ready (selected in the Explorer window; its path is on the clipboard).\n\n" +
                  "In Claude Desktop: Settings > Extensions > Advanced settings > Install Extension…\n" +
                  "Paste the path (Ctrl+V) and confirm, or drag the file onto Claude's Extensions page.\n\n") +
            "Then ask Claude about Rhino or the robot.",
            "Agent Connector: Connect Claude Desktop", MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    /// <summary>Adds or updates our section in Codex's config.toml, after showing exactly what changes.</summary>
    public static void Codex()
    {
        if (Relay() is not { } relay) return;
        string path = AgentSetup.CodexConfigPath;
        string? existing = File.Exists(path) ? File.ReadAllText(path) : null;
        string updated = AgentSetup.CodexConfig(existing, relay);
        if (updated == existing)
        {
            MessageBox.Show("Codex is already connected.", "Agent Connector: Connect Codex", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        var ok = MessageBox.Show(
            $"Add the DDU UR10 tools to Codex?\n\nThis changes {path}" +
            (existing is null ? " (a new file)" : " (the old file is kept as config.toml.bak)") + ":\n\n" +
            AgentSetup.CodexSection(relay) + "\nRestart Codex afterwards.",
            "Agent Connector: Connect Codex", MessageBoxButtons.OKCancel, MessageBoxIcon.Question, MessageBoxDefaultButton.Button1);
        if (ok != DialogResult.OK) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            if (existing is not null) File.Copy(path, path + ".bak", overwrite: true);
            File.WriteAllText(path, updated, new UTF8Encoding(false));
            RhinoApp.WriteLine("Agent Connector: Codex connected (" + path + "). Restart Codex.");
        }
        catch (Exception e)
        {
            MessageBox.Show("Could not write " + path + ": " + e.Message, "Agent Connector", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    /// <summary>Runs "claude mcp add" (user scope) after showing the command; without the CLI, copies the command.</summary>
    public static void ClaudeCode()
    {
        if (Relay() is not { } relay) return;
        string command = AgentSetup.ClaudeCodeCommand(relay);
        if (AgentSetup.FindClaudeCli() is not { } cli)
        {
            try { Clipboard.SetText(command); } catch (Exception) { }
            MessageBox.Show("Claude Code was not found on this computer. The command is on the clipboard; run it in a terminal:\n\n" + command,
                "Agent Connector: Connect Claude Code", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        var ok = MessageBox.Show("Add the DDU UR10 tools to Claude Code (all projects)?\n\nThis runs:\n" + command,
            "Agent Connector: Connect Claude Code", MessageBoxButtons.OKCancel, MessageBoxIcon.Question);
        if (ok != DialogResult.OK) return;
        Task.Run(() =>
        {
            Run(cli, AgentSetup.ClaudeCodeRemoveArgs);   // replaces an older entry; fails harmlessly when there is none
            var (code, output) = Run(cli, AgentSetup.ClaudeCodeAddArgs(relay));
            RhinoApp.InvokeOnUiThread((Action)(() => MessageBox.Show(
                code == 0 ? "Claude Code is connected. Start a new Claude Code session." : $"Claude Code answered (exit {code}):\n\n{output}",
                "Agent Connector: Connect Claude Code", MessageBoxButtons.OK, code == 0 ? MessageBoxIcon.Information : MessageBoxIcon.Warning)));
        });
    }

    static (int Code, string Output) Run(string exe, string[] args)
    {
        try
        {
            var psi = new ProcessStartInfo(exe) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
            foreach (var a in args) psi.ArgumentList.Add(a);
            // Started from the Dock, Rhino has a short PATH; a Claude Code installed with npm needs node from here.
            if (OperatingSystem.IsMacOS()) psi.Environment["PATH"] += ":/opt/homebrew/bin:/usr/local/bin";
            using var p = Process.Start(psi)!;
            var stdout = p.StandardOutput.ReadToEndAsync();
            var stderr = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(60_000))
            {
                p.Kill(true);
                return (-1, "no answer within 60 s");
            }
            return (p.ExitCode, (stdout.Result + stderr.Result).Trim());
        }
        catch (Exception e)
        {
            return (-1, e.Message);
        }
    }

    /// <summary>All three setups as text, for other apps or for doing it by hand.</summary>
    public static void Manual()
    {
        if (Relay() is not { } relay) return;
        var (command, arguments) = AgentSetup.RelayCommand(relay);
        string Json(string s) => System.Text.Json.JsonSerializer.Serialize(s);
        string desktop = "\"command\": " + Json(command) + (arguments.Length == 0 ? "" : ", \"args\": [" + string.Join(", ", arguments.Select(Json)) + "]");
        string text =
            "DDU UR10 Agent Connector: manual setup\n\n" +
            "Any MCP app (stdio): command\n  " + string.Join(" ", arguments.Prepend(command)) + "\n\n" +
            "Claude Desktop (claude_desktop_config.json):\n" +
            "{ \"mcpServers\": { \"ddu-ur10\": { " + desktop + " } } }\n\n" +
            "Codex (" + (OperatingSystem.IsMacOS() ? "~/.codex/config.toml" : "%USERPROFILE%\\.codex\\config.toml") + "):\n" + AgentSetup.CodexSection(relay) + "\n" +
            "Claude Code:\n  " + AgentSetup.ClaudeCodeCommand(relay) + "\n";
        try { Clipboard.SetText(text); } catch (Exception) { }
        MessageBox.Show(text + "\n(Copied to the clipboard.)", "Agent Connector: manual setup", MessageBoxButtons.OK, MessageBoxIcon.Information);
    }
}

/// <summary>One MCP server per Rhino, owned by one Agent Connector at a time.</summary>
internal static class AgentService
{
    static readonly object Gate = new();
    static McpServer? server;
    static AgentConnectorComponent? owner;
    static IDisposable? registration;
    static bool relayInstalled;

    internal const string Instructions =
        "This server is Rhino 8 + Grasshopper with the DDU UR10 plugin (a UR10 robot 'Ginger' or 'Fred' with a SCHUNK EGH " +
        "gripper, driven by UR Teleop in Sim, Rehearse or Real). The user sets what you may do with the Agent Connector's " +
        "Access: Read, Edit (change the Grasshopper document), Robot (confirm: the user approves each move in Rhino) or " +
        "Robot (direct). You cannot change Access; do not try to work around a refusal, ask the user instead. Call " +
        "robot_state before moving. Robot coordinates are the robot base frame in mm (Rhino world for the DDU robots); " +
        "poses are [x, y, z mm, rx, ry, rz rad] like the pendant, or planes. Moves keep the cell limits and the session's " +
        "speed cap, and any controller button stops them; each result says where the arm ended. After a protective stop " +
        "or e-stop only the user resets the robot. Edit tools change the user's definition, one undo step each; say what " +
        "you changed. Rhino geometry is in document units.";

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
            Access = () => Owner?.AccessText ?? "off",
        };
        AgentDocumentTools.Register(s, ctx);
        AgentRobotTools.Register(s, ctx);
        s.GroupBlocked = group =>
        {
            var o = Owner;
            if (o is null) return "The Agent Connector is off.";
            return group switch
            {
                "read" when !o.ReadOn => "The Agent Connector is off.",
                "edit" when !o.EditOn => $"Changing the Grasshopper document is not allowed: Access is {o.AccessText}. " +
                                         "Only the user changes Access, in Grasshopper.",
                "robot" when o.Permission == RobotPermission.Off => $"Robot tools are not allowed: Access is {o.AccessText}. " +
                                                                     "Only the user changes Access, in Grasshopper.",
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
            // A solution that started before Ctrl+E may still be running on another thread (hosts without a UI thread,
            // such as headless Rhino.Inside, run tool calls and their solutions on server threads): it must not start
            // the server again after Disable.
            if (c.SwitchedOff) return $"Agent Connector: disabled ({OsShell.Shortcut("E")}). Enable it to start again.";
            if (owner is not null && !ReferenceEquals(owner, c))
            {
                string where = owner.OnPingDocument()?.DisplayName ?? "another document";
                return $"Another Agent Connector ({where}) already runs. Disable that one first ({OsShell.Shortcut("E")}).";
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
            if (!relayInstalled)
            {
                // Keeps the relay the apps start at a path that plugin updates do not change.
                try { AgentSetup.InstallRelay(AgentConnect.PluginFolder); }
                catch (Exception e) { RhinoApp.WriteLine("Agent Connector: could not copy the relay: " + e.Message); }
                relayInstalled = true;
            }
            owner = c;
            return null;
        }
    }

    /// <summary>Records Ctrl+E (Disable) under the server lock, before <see cref="Release"/>.</summary>
    public static void SwitchOff(AgentConnectorComponent c, bool off)
    {
        lock (Gate) c.SwitchedOff = off;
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
