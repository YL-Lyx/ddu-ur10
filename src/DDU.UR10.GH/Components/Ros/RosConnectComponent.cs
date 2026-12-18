using System.Diagnostics;
using System.Drawing;
using System.Text;
using System.Windows.Forms;
using DDU.UR10.Core.Ros;
using Grasshopper.Kernel;
using Rhino;

namespace DDU.UR10.GH.Components.Ros;

/// <summary>
/// ROS Connect: starts DDU-UR10-ROS2 (a WSL distro with ROS 2 Jazzy, MoveIt 2 and the UR10 + EGH model) when no bridge
/// answers yet, connects to it over rosbridge and hands the connection to the other ROS components. The "sim" profile
/// simulates the robot (mock hardware): nothing here can move a real robot. Run false disconnects and stops what this
/// component started. Right-click: install WSL or DDU-UR10-ROS2, open the log.
/// </summary>
public sealed class RosConnectComponent : GH_Component
{
    static readonly Guid Id = new("35dbeda6-f31a-4821-9344-e103e3b39e9d");

    RosSessionLease? lease;
    IDisposable? lifetime;
    bool expirePending;
    string? installStatus;
    Task? installTask;
    CancellationTokenSource? installCts;

    public RosConnectComponent()
        : base("ROS Connect", "ROS",
            "Starts DDU-UR10-ROS2 (ROS 2 + MoveIt in WSL) if needed and connects to it. Profile \"sim\": a simulated UR10 " +
            "with the EGH; nothing here moves a real robot. Right-click to install WSL or DDU-UR10-ROS2.",
            DDU_UR10Info.Tab, RosInputs.Subcategory)
    {
    }

    public override Guid ComponentGuid => Id;
    public override GH_Exposure Exposure => GH_Exposure.primary;
    protected override Bitmap Icon => RosIcons.Connect;

    protected override void RegisterInputParams(GH_InputParamManager p)
    {
        p.AddBooleanParameter("Run", "Run", "True: start (if needed) and connect. False: disconnect, and stop DDU-UR10-ROS2 if this started it.",
            GH_ParamAccess.item, false);
        p.AddTextParameter("Profile", "Profile", "\"sim\": simulated UR10 + EGH, MoveIt, rosbridge on 127.0.0.1:9090 (ROS domain 20).",
            GH_ParamAccess.item, "sim");
    }

    protected override void RegisterOutputParams(GH_OutputParamManager p)
    {
        p.AddGenericParameter("Connection", "Connection", "To the other ROS components.", GH_ParamAccess.item);
        p.AddTextParameter("Status", "Status", "What is happening, in words.", GH_ParamAccess.item);
    }

    protected override void SolveInstance(IGH_DataAccess da)
    {
        bool run = false;
        string profileText = "sim";
        da.GetData(0, ref run);
        da.GetData(1, ref profileText);
        if (!RosProfile.TryParse(profileText, out var profile))
        {
            AddRuntimeMessage(GH_RuntimeMessageLevel.Error, $"Profile '{profileText}': only \"sim\" exists so far.");
            Release();
            da.SetData(1, "Unknown profile.");
            Message = "off";
            return;
        }

        if (installTask is { IsCompleted: false })
        {
            Message = "installing";
            da.SetData(1, installStatus ?? "Installing…");
            AddRuntimeMessage(GH_RuntimeMessageLevel.Remark, installStatus ?? "Installing…");
            return;
        }

        if (!run)
        {
            Release();
            Message = "off";
            da.SetData(1, (installStatus is null ? "" : installStatus + Environment.NewLine) +
                          "Off. Set Run to true to start DDU-UR10-ROS2 and connect.");
            return;
        }

        if (lease is not null && lease.Session.Profile != profile) Release();
        if (lease is null)
        {
            lease = RosSessions.Acquire(profile);
            lifetime = PluginLifetime.Register(lease);
            lease.Session.Changed += OnChanged;
            lease.Session.Start();
        }

        var s = lease.Session;
        da.SetData(0, new GH_RosConnection(s));
        da.SetData(1, StatusText(s));
        Message = s.State switch
        {
            RosSessionState.Ready => "ready",
            RosSessionState.Failed => "failed",
            RosSessionState.Lost => "reconnecting",
            RosSessionState.Off => "off",
            _ => "starting",
        };
        if (s.State == RosSessionState.Failed)
            AddRuntimeMessage(GH_RuntimeMessageLevel.Error, s.Status + Hint(s.Status));
        else if (!s.IsReady)
            AddRuntimeMessage(GH_RuntimeMessageLevel.Remark, s.Status);
    }

    static string Hint(string status) =>
        status.Contains("not installed", StringComparison.OrdinalIgnoreCase) ? " Right-click this component to install it." : "";

    static string StatusText(RosSession s)
    {
        var b = new StringBuilder();
        b.AppendLine($"{s.State}: {s.Status}");
        if (s.IsReady)
        {
            double age = s.JointsAge;
            b.AppendLine(double.IsFinite(age) ? $"Joint states: {s.JointMessages} received, newest {age:0.0} s ago" : "Joint states: none yet");
        }
        if (s.StartedEnvironment) b.AppendLine($"{RosEnvironment.DistroName} was started here; Run false stops it.");
        if (s.LogPath is not null) b.AppendLine($"Log: {s.LogPath}");
        return b.ToString().TrimEnd();
    }

    void OnChanged() => RhinoApp.InvokeOnUiThread((Action)(() =>
    {
        if (expirePending) return;
        var doc = OnPingDocument();
        if (doc is null) return;
        expirePending = true;
        doc.ScheduleSolution(5, _ =>
        {
            expirePending = false;
            ExpireSolution(false);
        });
    }));

    /// <summary>Lets go of the session; stopping DDU-UR10-ROS2 takes a few seconds, so it happens in the background.</summary>
    void Release()
    {
        var l = lease;
        if (l is null) return;
        lease = null;
        l.Session.Changed -= OnChanged;
        lifetime?.Dispose();
        lifetime = null;
        Task.Run(l.Dispose);
    }

    public override void RemovedFromDocument(GH_Document document)
    {
        installCts?.Cancel();
        Release();
        base.RemovedFromDocument(document);
    }

    public override void DocumentContextChanged(GH_Document document, GH_DocumentContext context)
    {
        if (context is GH_DocumentContext.Close or GH_DocumentContext.Unloaded) Release();
        base.DocumentContextChanged(document, context);
    }

    // ---- installing -------------------------------------------------------------------------------------------------

    protected override void AppendAdditionalComponentMenuItems(ToolStripDropDown menu)
    {
        base.AppendAdditionalComponentMenuItems(menu);
        bool busy = installTask is { IsCompleted: false };
        Menu_AppendItem(menu, "Check this PC (WSL, DDU-UR10-ROS2)", (_, _) => RunInstall("Checking", _ => Task.FromResult(Check())), !busy);
        Menu_AppendItem(menu, "Install WSL (administrator, then restart)…", (_, _) => InstallWsl(), !busy);
        Menu_AppendItem(menu, $"Download and install {RosEnvironment.DistroName} {RosInstaller.ExpectedVersion}…", (_, _) => Download(), !busy && lease is null);
        Menu_AppendItem(menu, $"Install {RosEnvironment.DistroName} from a file…", (_, _) => InstallFromFile(), !busy && lease is null);
        Menu_AppendItem(menu, "Cancel the download", (_, _) => installCts?.Cancel(), busy);
        Menu_AppendItem(menu, "Open the log folder", (_, _) => OpenFolder(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DDU_UR10", "ros2", "logs")));
        Menu_AppendSeparator(menu);
        Menu_AppendItem(menu, $"Remove {RosEnvironment.DistroName}…", (_, _) => Remove(), !busy && lease is null);
    }

    static string Check()
    {
        var e = RosEnvironment.Check();
        return $"Windows build {e.WindowsBuild}; WSL {(e.WslInstalled ? e.WslVersion ?? "installed (no version)" : "not installed")}; " +
               $"{RosEnvironment.DistroName} {(e.DistroInstalled ? e.DistroVersion ?? "installed, does not start" : "not installed")}" +
               (e.DistroInstalled && e.DistroVersion is { } v && v != RosInstaller.ExpectedVersion ? $" (this plugin is made for {RosInstaller.ExpectedVersion})" : "") +
               (e.Problem is null ? ". Ready." : $". {e.Problem}.");
    }

    void InstallWsl()
    {
        if (MessageBox.Show(
                "Install WSL (Windows Subsystem for Linux)?\n\nWindows asks for administrator rights. After it finishes, " +
                "restart the PC yourself, then come back and choose \"Download and install DDU-UR10-ROS2\".\n\n" +
                "If WSL later says that virtualization is off, turn on CPU virtualization (Intel VT-x / AMD-V) in the BIOS/UEFI.",
                "ROS Connect", MessageBoxButtons.OKCancel, MessageBoxIcon.Information) != DialogResult.OK) return;
        try
        {
            if (!RosEnvironment.StartWslInstall()) { installStatus = "WSL install cancelled."; ExpireSolution(true); return; }
            installStatus = "WSL install started in its own window. Restart the PC when it has finished.";
        }
        catch (Exception e) { installStatus = "WSL install failed to start: " + e.Message; }
        ExpireSolution(true);
    }

    void Download()
    {
        if (MessageBox.Show(
                $"Download {RosEnvironment.DistroName} {RosInstaller.ExpectedVersion} (about 0.9 GB) from\n{RosInstaller.ReleaseBase}\n" +
                $"and install it for this Windows user (about 3.5 GB on C:, no administrator rights)?",
                "ROS Connect", MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return;
        RunInstall("Downloading", async ct =>
        {
            var progress = new Progress<(long Done, long Total)>(p =>
            {
                installStatus = $"Downloading {RosEnvironment.DistroName}: {p.Done / 1048576.0:0} of {p.Total / 1048576.0:0} MB";
                OnChanged();
            });
            string archive = await RosInstaller.DownloadAsync(progress, ct).ConfigureAwait(false);
            installStatus = $"Installing {RosEnvironment.DistroName} (wsl --import, about half a minute)…";
            OnChanged();
            RosInstaller.Install(archive);
            File.Delete(archive);
            return $"{RosEnvironment.DistroName} installed. " + Check();
        });
    }

    void InstallFromFile()
    {
        using var dialog = new OpenFileDialog
        {
            Title = $"{RosEnvironment.DistroName} archive",
            Filter = $"{RosEnvironment.DistroName} archive (*.tar.gz)|*.tar.gz",
        };
        if (dialog.ShowDialog() != DialogResult.OK) return;
        string archive = dialog.FileName;
        RunInstall("Installing", ct =>
        {
            installStatus = $"Installing {RosEnvironment.DistroName} from {Path.GetFileName(archive)} (about half a minute)…";
            OnChanged();
            RosInstaller.Install(archive);
            return Task.FromResult($"{RosEnvironment.DistroName} installed (the archive was kept). " + Check());
        });
    }

    void Remove()
    {
        if (MessageBox.Show(
                $"Remove {RosEnvironment.DistroName}?\n\nIts virtual disk ({RosEnvironment.DefaultInstallDir}) is deleted. " +
                "Your other WSL distros are not touched. You can install it again later.",
                "ROS Connect", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
        RunInstall("Removing", _ =>
        {
            RosEnvironment.Remove();
            return Task.FromResult($"{RosEnvironment.DistroName} removed.");
        });
    }

    void RunInstall(string what, Func<CancellationToken, Task<string>> work)
    {
        installCts?.Dispose();
        installCts = new CancellationTokenSource();
        var ct = installCts.Token;
        installStatus = what + "…";
        installTask = Task.Run(async () =>
        {
            try { installStatus = await work(ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { installStatus = $"{what} cancelled (a download goes on where it stopped next time)."; }
            catch (Exception e) { installStatus = $"{what} failed: {e.Message}"; }
            OnChanged();
        });
        ExpireSolution(true);
    }

    static void OpenFolder(string folder)
    {
        try
        {
            Directory.CreateDirectory(folder);
            Process.Start(new ProcessStartInfo(folder) { UseShellExecute = true });
        }
        catch (Exception e) { MessageBox.Show(e.Message, "ROS Connect"); }
    }
}
