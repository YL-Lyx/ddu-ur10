using System.Diagnostics;
using System.Text;

namespace DDU.UR10.Core.Ros;

/// <summary>What <see cref="RosEnvironment.Check"/> found on this PC.</summary>
/// <param name="WindowsBuild">Windows build number (WSL 2 needs 19041 or newer).</param>
/// <param name="WslInstalled">wsl.exe works and WSL is installed (not just the stub that offers to install it).</param>
/// <param name="WslVersion">e.g. "3.0.5.0"; null for the old WSL built into Windows 10 (no --version).</param>
/// <param name="DistroInstalled">The DDU-UR10-ROS2 distro is registered.</param>
/// <param name="DistroVersion">The version inside it (/etc/ddu-ur10-ros2/version), or null.</param>
/// <param name="Problem">What stops the next step, in plain words; null when everything is ready.</param>
public sealed record RosEnvironmentStatus(int WindowsBuild, bool WslInstalled, string? WslVersion, bool DistroInstalled,
    string? DistroVersion, string? Problem)
{
    public bool Ready => Problem is null;
}

/// <summary>
/// The DDU-UR10-ROS2 environment: a WSL distro with ROS 2 Jazzy, MoveIt 2, the UR driver, rosbridge and the DDU
/// packages, built by ros/distro/build.ps1. This class finds it, starts and stops it, and installs or removes it.
/// Every call runs wsl.exe and can take seconds: never call it on Rhino's UI thread.
/// Only the distro named <see cref="DistroName"/> is ever started, stopped, imported or removed.
/// </summary>
public static class RosEnvironment
{
    public const string DistroName = "DDU-UR10-ROS2";

    /// <summary>Oldest Windows build with WSL 2 (Windows 10 2004).</summary>
    public const int MinWindowsBuild = 19041;

    /// <summary>rosbridge of the "sim" profile. 127.0.0.1, not localhost: localhost tries IPv6 first (slow).</summary>
    public static readonly Uri SimUri = new("ws://127.0.0.1:9090");

    /// <summary>Default place for the distro's virtual disk: %LOCALAPPDATA%\DDU_UR10\ros2\DDU-UR10-ROS2.</summary>
    public static string DefaultInstallDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DDU_UR10", "ros2", DistroName);

    static string WslExe => Path.Combine(Environment.SystemDirectory, "wsl.exe");

    /// <summary>Looks at Windows, WSL and the distro. Never changes anything.</summary>
    public static RosEnvironmentStatus Check()
    {
        int build = Environment.OSVersion.Version.Build;
        if (!OperatingSystem.IsWindows())
            return new(build, false, null, false, null, "DDU-UR10-ROS2 runs in WSL on Windows only");
        if (build < MinWindowsBuild)
            return new(build, false, null, false, null, $"Windows build {build} is too old for WSL 2 (needs {MinWindowsBuild} or newer: Windows 10 2004 or Windows 11)");
        if (!File.Exists(WslExe))
            return new(build, false, null, false, null, "WSL is not installed");

        var version = Run(["--version"], TimeSpan.FromSeconds(15));
        string? wslVersion = version.ExitCode == 0 ? ParseWslVersion(version.Output) : null;
        var list = Run(["--list", "--quiet"], TimeSpan.FromSeconds(15));
        if (list.ExitCode != 0 && wslVersion is null)
            return new(build, false, null, false, null, "WSL is not installed");

        bool installed = ParseDistroList(list.Output).Contains(DistroName, StringComparer.OrdinalIgnoreCase);
        if (!installed)
            return new(build, true, wslVersion, false, null, $"{DistroName} is not installed");

        var v = Run(["-d", DistroName, "--exec", "cat", "/etc/ddu-ur10-ros2/version"], TimeSpan.FromSeconds(60));
        string? distroVersion = v.ExitCode == 0 ? v.Output.Trim() : null;
        string? problem = distroVersion is null
            ? $"{DistroName} does not start: {FirstLine(v.Output)}" + (LooksLikeNoVirtualization(v.Output)
                ? " (turn on CPU virtualization in the BIOS/UEFI settings)" : "")
            : null;
        return new(build, true, wslVersion, true, distroVersion, problem);
    }

    /// <summary>
    /// Starts the "sim" profile (simulated UR10 + EGH, MoveIt, rosbridge on <see cref="SimUri"/>) and returns the
    /// wsl.exe process; its output goes to <paramref name="onOutput"/> (any thread). Stop it with <see cref="Stop"/>.
    /// </summary>
    public static Process StartSim(Action<string>? onOutput = null)
    {
        var psi = StartInfo(["-d", DistroName, "--exec", "ddu-ur10-ros2", "start", "sim"]);
        var p = new Process { StartInfo = psi, EnableRaisingEvents = true };
        if (onOutput is not null)
        {
            p.OutputDataReceived += (_, e) => { if (e.Data is not null) onOutput(e.Data); };
            p.ErrorDataReceived += (_, e) => { if (e.Data is not null) onOutput(e.Data); };
        }
        p.Start();
        p.BeginOutputReadLine();
        p.BeginErrorReadLine();
        return p;
    }

    /// <summary>Stops everything in the DDU-UR10-ROS2 distro (wsl --terminate). Other distros are not touched.</summary>
    public static void Stop() => Run(["--terminate", DistroName], TimeSpan.FromSeconds(30));

    /// <summary>Registers a downloaded DDU-UR10-ROS2-&lt;version&gt;.tar.gz as the distro (no administrator rights).</summary>
    public static void Import(string archive, string? installDir = null)
    {
        installDir ??= DefaultInstallDir;
        Directory.CreateDirectory(installDir);
        var r = Run(["--import", DistroName, installDir, archive, "--version", "2"], TimeSpan.FromMinutes(20));
        if (r.ExitCode != 0) throw new InvalidOperationException($"wsl --import failed: {FirstLine(r.Output)}");
    }

    /// <summary>Removes the DDU-UR10-ROS2 distro and its virtual disk (wsl --unregister).</summary>
    public static void Remove()
    {
        var r = Run(["--unregister", DistroName], TimeSpan.FromMinutes(2));
        if (r.ExitCode != 0) throw new InvalidOperationException($"wsl --unregister failed: {FirstLine(r.Output)}");
    }

    /// <summary>
    /// Starts "wsl --install --no-distribution" with administrator rights: Windows asks the user (UAC). Returns
    /// false if the user said no. A restart is needed afterwards; this never restarts the PC.
    /// </summary>
    public static bool StartWslInstall()
    {
        var psi = new ProcessStartInfo(WslExe, "--install --no-distribution") { UseShellExecute = true, Verb = "runas" };
        try
        {
            using var p = Process.Start(psi);
            return p is not null;
        }
        catch (System.ComponentModel.Win32Exception e) when (e.NativeErrorCode == 1223)   // ERROR_CANCELLED: UAC "No"
        {
            return false;
        }
    }

    internal static string? ParseWslVersion(string output)
    {
        // First line, e.g. "WSL version: 3.0.5.0" (localised label, so take the last token).
        string first = FirstLine(output);
        string last = first.Split(' ', StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? "";
        return last.Length > 0 && char.IsDigit(last[0]) ? last : null;
    }

    internal static string[] ParseDistroList(string output) =>
        output.Split('\n').Select(l => l.Trim().Trim('\0')).Where(l => l.Length > 0).ToArray();

    static bool LooksLikeNoVirtualization(string output) =>
        output.Contains("0x80370102", StringComparison.OrdinalIgnoreCase) ||
        output.Contains("HCS_E_HYPERV_NOT_INSTALLED", StringComparison.OrdinalIgnoreCase) ||
        output.Contains("virtualization", StringComparison.OrdinalIgnoreCase);

    static string FirstLine(string s) => s.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0) ?? "";

    static ProcessStartInfo StartInfo(IEnumerable<string> args)
    {
        var psi = new ProcessStartInfo(WslExe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        psi.Environment["WSL_UTF8"] = "1";   // wsl.exe's own messages in UTF-8 instead of UTF-16
        foreach (string a in args) psi.ArgumentList.Add(a);
        return psi;
    }

    /// <summary>Runs wsl.exe and returns its exit code and combined output; kills it after <paramref name="timeout"/>.</summary>
    static (int ExitCode, string Output) Run(IEnumerable<string> args, TimeSpan timeout)
    {
        using var p = new Process { StartInfo = StartInfo(args) };
        var output = new StringBuilder();
        p.OutputDataReceived += (_, e) => { if (e.Data is not null) lock (output) output.AppendLine(e.Data); };
        p.ErrorDataReceived += (_, e) => { if (e.Data is not null) lock (output) output.AppendLine(e.Data); };
        try { p.Start(); }
        catch (System.ComponentModel.Win32Exception e) { return (-1, e.Message); }
        p.BeginOutputReadLine();
        p.BeginErrorReadLine();
        if (!p.WaitForExit(timeout))
        {
            try { p.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            return (-1, $"wsl.exe {string.Join(' ', p.StartInfo.ArgumentList)} did not finish within {timeout.TotalSeconds:0} s");
        }
        p.WaitForExit();
        lock (output) return (p.ExitCode, output.ToString());
    }
}
