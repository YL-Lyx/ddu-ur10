using DDU.UR10.Core.Net;
using DDU.UR10.Core.Os;
using DDU.UR10.Core.Teleop;
using DDU.UR10.TestKit;

namespace DDU.UR10.Core.Tests;

/// <summary>The parts that differ between Windows and macOS.</summary>
public static class OsTests
{
    [Test]
    public static void OpenCommands()
    {
        var folder = OsShell.FolderCommand("/Users/a b/cells", mac: true);
        Assert.Equal("/usr/bin/open", folder.FileName);
        Assert.Equal("/Users/a b/cells", folder.ArgumentList.Single(), "one argument, spaces kept");
        Assert.False(folder.UseShellExecute, "macOS: started directly");
        Assert.Equal("-e|/Users/a b/Ginger.json", string.Join("|", OsShell.TextCommand("/Users/a b/Ginger.json", mac: true).ArgumentList));
        Assert.Equal("https://example.com/", OsShell.UrlCommand("https://example.com/", mac: true).ArgumentList.Single());

        Assert.True(OsShell.FolderCommand(@"C:\a b", mac: false) is { FileName: @"C:\a b", UseShellExecute: true }, "Windows: Explorer");
        Assert.True(OsShell.TextCommand(@"C:\a b\x.json", mac: false) is { FileName: "notepad.exe", Arguments: "\"C:\\a b\\x.json\"" }, "Windows: Notepad");
        Assert.True(OsShell.UrlCommand("https://example.com/", mac: false) is { FileName: "https://example.com/", UseShellExecute: true }, "Windows: browser");
        Assert.Equal("-R|/Users/a b/x.mcpb", string.Join("|", OsShell.ShowCommand("/Users/a b/x.mcpb", mac: true).ArgumentList));
        Assert.True(OsShell.ShowCommand(@"C:\a b\x.mcpb", mac: false) is { FileName: "explorer.exe", Arguments: "/select,\"C:\\a b\\x.mcpb\"" }, "Windows: selected in Explorer");
        if (OperatingSystem.IsMacOS()) Assert.True(File.Exists("/usr/bin/open"), "open exists");
    }

    [Test]
    public static void KeepAwakeIsCounted()
    {
        KeepAwake.Release();   // without an Acquire: nothing happens
        KeepAwake.Acquire();
        KeepAwake.Acquire();
        var helper = KeepAwake.Helper;
        Assert.Equal(OperatingSystem.IsMacOS(), helper is not null, "caffeinate runs on macOS only");
        int pid = helper?.Id ?? 0;
        if (helper is not null) Assert.False(helper.WaitForExit(500), "caffeinate keeps running");
        KeepAwake.Release();
        if (helper is not null) Assert.False(helper.HasExited, "still held once");
        KeepAwake.Release();
        Assert.True(KeepAwake.Helper is null, "released");
        if (pid == 0) return;
        for (int i = 0; i < 50 && Runs(pid); i++) Thread.Sleep(100);
        Assert.False(Runs(pid), "caffeinate ended");
    }

    static bool Runs(int pid)
    {
        try
        {
            using var p = System.Diagnostics.Process.GetProcessById(pid);
            return !p.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    [Test]
    public static void NoRouteNamesTheLocalNetworkPermission()
    {
        string mac = ConnectFailureException.Describe(ConnectFailureKind.Unreachable, "192.168.1.101", 30004, mac: true);
        string windows = ConnectFailureException.Describe(ConnectFailureKind.Unreachable, "192.168.1.101", 30004, mac: false);
        Assert.True(mac.Contains("Local Network", StringComparison.Ordinal), mac);
        Assert.False(windows.Contains("Local Network", StringComparison.Ordinal), windows);
    }

    [Test]
    public static void CellsFolderTextMatchesTheFolder()
    {
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string expanded = CellConfig.CellsFolderText.Replace("~", home, StringComparison.Ordinal)
            .Replace("%APPDATA%", Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), StringComparison.Ordinal);
        string real = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "DDU_UR10", "cells");
        if (OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()) Assert.Equal(real, expanded);
    }
}
