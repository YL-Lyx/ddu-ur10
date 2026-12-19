using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.Text.Json;
using System.Windows.Forms;
using DDU.UR10.Core.Os;
using DDU.UR10.GH.Components.Teleop;
using Grasshopper.Kernel;
using Rhino;

namespace DDU.UR10.GH.Components.Agent;

/// <summary>Robot permission set by the user in the Agent Connector. No tool can change it.</summary>
internal enum RobotPermission { Off, Confirm, Direct }

/// <summary>What the tools see of the connector: its document, the teleop session and the user's permissions.</summary>
internal sealed class AgentContext
{
    public required Func<GH_Document?> Document { get; init; }
    public required Func<TeleopHandle?> Teleop { get; init; }
    public required Func<RobotPermission> Permission { get; init; }
    public required Func<string> Access { get; init; }
}

/// <summary>Runs Rhino and Grasshopper work on the UI thread and waits for it.</summary>
internal static class Ui
{
    public static Task<T> Run<T>(Func<T> work, double seconds = 30)
    {
        if (!RhinoApp.InvokeRequired)
        {
            try { return Task.FromResult(work()); }
            catch (Exception e) { return Task.FromException<T>(e); }
        }
        var done = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        RhinoApp.InvokeOnUiThread((Action)(() =>
        {
            try { done.TrySetResult(work()); }
            catch (Exception e) { done.TrySetException(e); }
        }));
        return done.Task.WaitAsync(TimeSpan.FromSeconds(seconds));
    }
}

/// <summary>Small helpers for tool arguments and results.</summary>
internal static class Args
{
    public static string? Str(JsonElement a, string name) =>
        a.ValueKind == JsonValueKind.Object && a.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    public static double? Num(JsonElement a, string name) =>
        a.ValueKind == JsonValueKind.Object && a.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : null;

    public static bool? Bool(JsonElement a, string name) =>
        a.ValueKind == JsonValueKind.Object && a.TryGetProperty(name, out var v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? v.GetBoolean() : null;

    public static JsonElement? Get(JsonElement a, string name) =>
        a.ValueKind == JsonValueKind.Object && a.TryGetProperty(name, out var v) && v.ValueKind != JsonValueKind.Null ? v : null;

    public static double[]? Numbers(JsonElement a, string name)
    {
        if (Get(a, name) is not { ValueKind: JsonValueKind.Array } v) return null;
        return v.EnumerateArray().Select(x => x.ValueKind == JsonValueKind.Number ? x.GetDouble() : double.NaN).ToArray();
    }

    public static Guid Id(JsonElement a, string name = "id") =>
        Guid.TryParse(Str(a, name), out var g) ? g : throw new ArgumentException($"'{name}' must be an object id (a GUID from gh_document or rhino_objects).");

    public static double R(double v, int digits = 4) => double.IsFinite(v) ? Math.Round(v, digits) : double.NaN;

    public static double[] R(IEnumerable<double> v, int digits = 4) => v.Select(x => R(x, digits)).ToArray();

    public static string Inv(FormattableString s) => s.ToString(CultureInfo.InvariantCulture);
}

/// <summary>The approval window for Confirm mode: Move or Don't move, refused after a timeout.</summary>
internal static class AgentApproval
{
    /// <summary>Asks on the UI thread. True only when the user clicks Move in time.</summary>
    public static bool Ask(string title, string text, int seconds)
    {
        using var form = new Form
        {
            Text = title,
            FormBorderStyle = FormBorderStyle.FixedDialog,
            StartPosition = FormStartPosition.CenterScreen,
            MinimizeBox = false,
            MaximizeBox = false,
            TopMost = true,
            ShowInTaskbar = true,
            ClientSize = new Size(520, 260),
            Font = new Font(OsShell.UiFont, 9.5f),
        };
        var label = new Label { Text = text, Location = new Point(16, 14), Size = new Size(488, 170) };
        var countdown = new Label { Location = new Point(16, 222), Size = new Size(250, 22), ForeColor = SystemColors.GrayText };
        var move = new Button { Text = "Move", DialogResult = DialogResult.Yes, Location = new Point(290, 216), Size = new Size(100, 30) };
        var no = new Button { Text = "Don't move", DialogResult = DialogResult.No, Location = new Point(400, 216), Size = new Size(104, 30) };
        form.Controls.AddRange([label, countdown, move, no]);
        form.AcceptButton = no;      // Enter does not approve by accident
        form.CancelButton = no;
        int left = seconds;
        countdown.Text = $"Refused automatically in {left} s";
        using var timer = new System.Windows.Forms.Timer { Interval = 1000 };
        timer.Tick += (_, _) =>
        {
            left--;
            countdown.Text = $"Refused automatically in {left} s";
            if (left <= 0)
            {
                form.DialogResult = DialogResult.No;
                form.Close();
            }
        };
        form.Shown += (_, _) => { no.Focus(); timer.Start(); };
        return form.ShowDialog() == DialogResult.Yes;
    }
}

/// <summary>The connector's icon, drawn in code (24 x 24).</summary>
internal static class AgentIcons
{
    static Bitmap? connector;

    /// <summary>A chat bubble with a plug.</summary>
    public static Bitmap Connector => connector ??= Draw(g =>
    {
        using var body = new SolidBrush(Color.FromArgb(45, 45, 48));
        using var path = new GraphicsPath();
        path.AddArc(2, 2, 8, 8, 180, 90);
        path.AddArc(14, 2, 8, 8, 270, 90);
        path.AddArc(14, 10, 8, 8, 0, 90);
        path.AddLine(18, 18, 9, 18);
        path.AddLine(9, 18, 4, 22);
        path.AddLine(4, 22, 5, 18);
        path.AddArc(2, 10, 8, 8, 90, 90);
        path.CloseFigure();
        g.FillPath(body, path);
        using var gold = new SolidBrush(Color.FromArgb(220, 170, 40));
        g.FillRectangle(gold, 8, 7, 2, 4);
        g.FillRectangle(gold, 14, 7, 2, 4);
        using var blue = new SolidBrush(Color.FromArgb(30, 110, 200));
        g.FillRectangle(blue, 7, 10, 10, 3);
    });

    static Bitmap Draw(Action<Graphics> paint)
    {
        var bmp = new Bitmap(24, 24);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        paint(g);
        return bmp;
    }
}
