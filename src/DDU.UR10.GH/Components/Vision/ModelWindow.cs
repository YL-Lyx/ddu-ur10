using System.Diagnostics;
using DDU.UR10.Vision;
using DDU.UR10.Vision.Inference;
using DDU.UR10.Vision.Models;
using Eto.Drawing;
using Eto.Forms;
using Rhino;
using Application = Eto.Forms.Application;
using Button = Eto.Forms.Button;
using Color = Eto.Drawing.Color;
using Control = Eto.Forms.Control;
using DialogResult = Eto.Forms.DialogResult;
using HorizontalAlignment = Eto.Forms.HorizontalAlignment;
using MessageBox = Eto.Forms.MessageBox;
using MessageBoxButtons = Eto.Forms.MessageBoxButtons;
using Orientation = Eto.Forms.Orientation;
using Panel = Eto.Forms.Panel;
using ProgressBar = Eto.Forms.ProgressBar;
using SystemFonts = Eto.Drawing.SystemFonts;
using Font = Eto.Drawing.Font;
using Form = Eto.Forms.Form;
using Label = Eto.Forms.Label;
using Padding = Eto.Drawing.Padding;
using Size = Eto.Drawing.Size;
using SystemFont = Eto.Drawing.SystemFont;

namespace DDU.UR10.GH.Components.Vision;

/// <summary>
/// "DDU UR10 vision models": every model this plugin version knows, with Download, Cancel, Delete and Import from
/// folder (COMPONENTS.md section 3.1). Opened only from a model component (Get model, or Models... in its menu).
/// </summary>
internal sealed class ModelWindow : Form
{
    static ModelWindow? open;

    readonly UITimer _timer;
    readonly StackLayout _rows = new() { Spacing = 6, HorizontalContentAlignment = HorizontalAlignment.Stretch };
    readonly Label _header = new() { Wrap = WrapMode.Word };
    readonly Label _importText = new() { Wrap = WrapMode.Word };
    string? _focus;
    volatile bool _dirty = true;

    ModelWindow()
    {
        Title = "DDU UR10 vision models";
        Resizable = true;
        MinimumSize = new Size(760, 420);
        Padding = new Padding(12);
        var import = new Button { Text = "Import from folder..." };
        import.Click += (_, _) => Import();
        var folder = new Button { Text = "Open models folder" };
        folder.Click += (_, _) =>
        {
            Directory.CreateDirectory(ModelStore.Root);
            Process.Start(new ProcessStartInfo("explorer.exe", ModelStore.Root) { UseShellExecute = true });
        };
        Content = new StackLayout
        {
            Spacing = 10,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Items =
            {
                _header,
                new StackLayout { Orientation = Orientation.Horizontal, Spacing = 8, Items = { import, folder } },
                _importText,
                new StackLayoutItem(new Scrollable { Content = _rows, Border = BorderType.None }, true),
            },
        };
        _timer = new UITimer { Interval = 0.3 };
        _timer.Elapsed += (_, _) => { if (_dirty) Rebuild(); };
        ModelDownloads.Changed += OnChanged;
        Shown += (_, _) => _timer.Start();
        Closed += (_, _) =>
        {
            _timer.Stop();
            ModelDownloads.Changed -= OnChanged;
            if (open == this) open = null;
        };
        Rebuild();
    }

    void OnChanged(string id) => _dirty = true;

    /// <summary>Opens the window (or brings it forward), scrolled to and highlighting <paramref name="modelId"/>.</summary>
    public static void Open(string? modelId = null)
    {
        RhinoApp.InvokeOnUiThread((Action)(() =>
        {
            open ??= new ModelWindow();
            open._focus = modelId;
            open._dirty = true;
            open.Owner = Rhino.UI.RhinoEtoApp.MainWindow;
            open.Show();
            open.BringToFront();
        }));
    }

    void Rebuild()
    {
        _dirty = false;
        long used = 0;
        try { used = ModelStore.DiskUse(); } catch { /* folder being written */ }
        _header.Text = $"{OnnxHost.Status}\nModels folder: {ModelStore.Root} ({ModelCatalog.FormatSize(used)} used). " +
            "Downloads start only when you click Download; nothing is checked or fetched in the background.";
        _rows.Items.Clear();
        if (ModelCatalog.All.Count == 0)
            _rows.Items.Add(new Label { Text = "This plugin version lists no models." });
        foreach (var m in ModelCatalog.All) _rows.Items.Add(Row(m));
        foreach (var (id, version, dir) in ModelStore.OldVersions())
        {
            var delete = new Button { Text = "Delete" };
            delete.Click += (_, _) => { try { ModelRuntime.Unload(id); Directory.Delete(dir, true); } catch (Exception e) { MessageBox.Show(this, e.Message); } _dirty = true; };
            _rows.Items.Add(new StackLayout
            {
                Orientation = Orientation.Horizontal, Spacing = 8, VerticalContentAlignment = VerticalAlignment.Center,
                Items = { new Label { Text = $"{id} version {version}: not used by this plugin version." }, delete },
            });
        }
    }

    Control Row(ModelInfo m)
    {
        var state = ModelStore.StateOf(m);
        var job = ModelDownloads.StateOf(m.Id);
        bool running = job?.Running == true;
        var name = new Label { Text = m.Label, Font = SystemFonts.Bold(), Width = 210 };
        var used = new Label { Text = string.Join(", ", m.UsedBy), Wrap = WrapMode.Word, Width = 200 };
        var size = new Label { Text = ModelCatalog.FormatSize(m.Size), Width = 70 };
        var licence = new LinkButton { Text = m.Licence, Width = 90 };
        licence.Click += (_, _) => OpenLicence(m);
        var stateText = new Label { Wrap = WrapMode.Word };
        var actions = new StackLayout { Orientation = Orientation.Horizontal, Spacing = 6 };
        if (running)
        {
            stateText.Text = job!.Text;
            actions.Items.Add(new ProgressBar { MinValue = 0, MaxValue = 1000, Value = (int)(job.Fraction * 1000), Width = 120 });
            var cancel = new Button { Text = "Cancel" };
            cancel.Click += (_, _) => ModelDownloads.Cancel(m.Id);
            actions.Items.Add(cancel);
        }
        else if (state == ModelState.Installed)
        {
            stateText.Text = "Installed";
            var delete = new Button { Text = "Delete" };
            delete.Click += (_, _) => Delete(m);
            actions.Items.Add(delete);
        }
        else
        {
            stateText.Text = job is { Failed: true } ? job.Text
                : job is not null && job.Text.StartsWith("Cancelled", StringComparison.Ordinal) ? job.Text
                : state == ModelState.Damaged ? "Files damaged or changed: download again." : "Not installed";
            var download = new Button { Text = "Download" };
            download.Click += (_, _) => Download(m);
            actions.Items.Add(download);
        }
        var row = new TableLayout
        {
            Spacing = new Size(8, 2),
            Rows =
            {
                new TableRow(name, used, size, licence, new TableCell(stateText, true), actions),
            },
        };
        var panel = new Panel { Content = row, Padding = new Padding(6) };
        if (_focus == m.Id) panel.BackgroundColor = Color.FromArgb(255, 244, 214);
        return panel;
    }

    void Download(ModelInfo m)
    {
        string text = $"{m.Label}\n\nSize: {ModelCatalog.FormatSize(m.Size)}\nLicence: {m.Licence}\n" +
            (m.Origin.Length > 0 ? $"Source: {m.Origin}\n" : "") +
            $"\nDownloaded from {new Uri(ModelCatalog.BaseUrl).Host} into {ModelStore.FolderOf(m)}, checked against the SHA-256 in this plugin. " +
            "Rhino stays usable while it downloads.\n\nDownload now?";
        if (MessageBox.Show(this, text, "Download model", MessageBoxButtons.YesNo, MessageBoxType.Question) != DialogResult.Yes) return;
        ModelDownloads.Start(m);
        _dirty = true;
    }

    void Delete(ModelInfo m)
    {
        if (MessageBox.Show(this, $"Delete {m.Label} ({ModelCatalog.FormatSize(m.Size)}) from this PC? Components that use it will ask for it again.",
                "Delete model", MessageBoxButtons.YesNo, MessageBoxType.Question) != DialogResult.Yes) return;
        try
        {
            ModelRuntime.Unload(m.Id);
            ModelStore.Delete(m);
            ModelDownloads.NotifyChanged(m.Id);
        }
        catch (Exception e)
        {
            MessageBox.Show(this, "Could not delete: " + e.Message, "Delete model", MessageBoxType.Error);
        }
        _dirty = true;
    }

    void OpenLicence(ModelInfo m)
    {
        var file = m.Files.FirstOrDefault(f => f.Name.StartsWith("LICENSE", StringComparison.Ordinal));
        string? local = file is null ? null : ModelStore.PathOf(m, file.Name);
        try
        {
            if (local is not null && File.Exists(local)) Process.Start(new ProcessStartInfo("notepad.exe", $"\"{local}\"") { UseShellExecute = true });
            else if (m.LicenceUrl.Length > 0) Process.Start(new ProcessStartInfo(m.LicenceUrl) { UseShellExecute = true });
        }
        catch (Exception e) { VisionLog.Write("Open licence: " + e.Message); }
    }

    void Import()
    {
        var dialog = new SelectFolderDialog { Title = "Folder with the DDU UR10 models (for example on the DDU shared drive)" };
        if (dialog.ShowDialog(this) != DialogResult.Ok) return;
        string folder = dialog.Directory;
        _importText.Text = "Checking the files...";
        var progress = new Progress<string>(t => Application.Instance.AsyncInvoke(() => _importText.Text = t));
        Task.Run(() =>
        {
            string report;
            try { report = ModelStore.Import(folder, progress); }
            catch (Exception e) { report = "Import failed: " + e.Message; }
            foreach (var m in ModelCatalog.All) ModelDownloads.NotifyChanged(m.Id);
            Application.Instance.AsyncInvoke(() => { _importText.Text = report; _dirty = true; });
        });
    }
}
