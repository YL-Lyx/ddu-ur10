using DDU.UR10.Vision;
using Eto.Drawing;
using Eto.Forms;
using Bitmap = Eto.Drawing.Bitmap;
using Font = Eto.Drawing.Font;
using Form = Eto.Forms.Form;
using HorizontalAlignment = Eto.Forms.HorizontalAlignment;
using Label = Eto.Forms.Label;
using Padding = Eto.Drawing.Padding;
using Size = Eto.Drawing.Size;
using SystemFont = Eto.Drawing.SystemFont;
using TextAlignment = Eto.Forms.TextAlignment;

namespace DDU.UR10.GH.Components.Vision;

/// <summary>A large QR code per network address plus the PIN, for scanning from a distance. Updates itself.</summary>
internal sealed class PairingWindow : Form
{
    static PairingWindow? open;

    readonly PhoneCameraComponent _owner;
    readonly UITimer _timer;
    string _key = "";

    PairingWindow(PhoneCameraComponent owner)
    {
        _owner = owner;
        Title = "Phone Camera: pair a phone";
        Resizable = true;
        Padding = new Padding(16);
        BackgroundColor = Colors.White;
        _timer = new UITimer { Interval = 1.0 };
        _timer.Elapsed += (_, _) => Rebuild();
        Shown += (_, _) => _timer.Start();
        Closed += (_, _) =>
        {
            _timer.Stop();
            if (open == this) open = null;
        };
        Rebuild();
    }

    public static void ShowFor(PhoneCameraComponent owner)
    {
        if (open is not null && open._owner == owner)
        {
            open.BringToFront();
            return;
        }
        open?.Close();
        open = new PairingWindow(owner);
        open.Owner = Rhino.UI.RhinoEtoApp.MainWindow;
        open.Show();
    }

    void Rebuild()
    {
        var hub = CameraService.Current;
        string key = hub is null ? "off" : hub.Stage + "|" + hub.Pin + "|" + string.Join("|", hub.PairingUrls.Select(u => u.Url));
        if (key == _key) return;
        _key = key;

        var layout = new StackLayout { Spacing = 10, HorizontalContentAlignment = HorizontalAlignment.Center };
        if (hub is null)
        {
            layout.Items.Add(new Label { Text = "The camera is off (Run is false)." });
            Content = layout;
            return;
        }
        layout.Items.Add(new Label
        {
            Text = "Scan with the phone's camera app. The phone must be on the same Wi-Fi as this computer, or this computer on the phone's hotspot.\n" +
                   "First time: the phone warns about the certificate. Tap Advanced (Show details), then Proceed.",
            Wrap = WrapMode.Word,
            Width = 520,
        });
        var urls = hub.PairingUrls;
        if (urls.Count == 0)
            layout.Items.Add(new Label { Text = "No usable network address. Connect this computer to Wi-Fi or to the phone's hotspot." });
        foreach (var (url, adapter) in urls)
        {
            layout.Items.Add(new ImageView { Image = QrImage(url), Size = new Size(320, 320) });
            string plain = url.Split('#')[0];
            layout.Items.Add(new Label { Text = $"{adapter}: {plain}", TextAlignment = TextAlignment.Center });
        }
        layout.Items.Add(new Label
        {
            Text = "Or open the address above and enter  " + PhoneCameraComponent.FormatPin(hub.Pin),
            Font = new Font(SystemFont.Bold, 14),
            TextAlignment = TextAlignment.Center,
        });
        layout.Items.Add(new Label { Text = PhoneCameraComponent.Hint(hub), Wrap = WrapMode.Word, Width = 520, TextColor = Colors.DimGray });
        Content = new Scrollable { Content = layout, Border = BorderType.None };
    }

    static Bitmap QrImage(string url)
    {
        using System.Drawing.Bitmap bmp = QrCode.Encode(url).ToBitmap(moduleSize: 8, border: 3);
        using var stream = new MemoryStream();
        bmp.Save(stream, System.Drawing.Imaging.ImageFormat.Png);
        stream.Position = 0;
        return new Bitmap(stream);
    }
}
