using System.Diagnostics;
using System.Globalization;
using DDU.UR10.Core.Pad;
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
/// Controller test (DESIGN.md section 6): every button, the sticks, USB / Bluetooth, battery, report rate and the largest
/// gap, live. Uses the running session's reader, or its own when teleop is off. Never moves anything.
/// </summary>
internal sealed class ControllerTestWindow : Form
{
    static ControllerTestWindow? open;

    readonly TeleopComponent owner;
    readonly UITimer timer;
    readonly Label device, rates, sticks, buttons, hint;
    PadReader? ownReader;

    ControllerTestWindow(TeleopComponent owner)
    {
        this.owner = owner;
        Title = "UR Teleop: controller test";
        Resizable = true;
        ClientSize = new Size(620, 360);
        Padding = new Padding(12);
        var mono = new Font(FontFamilies.Monospace, 10);
        device = new Label { Font = mono };
        rates = new Label { Font = mono };
        sticks = new Label { Font = mono };
        buttons = new Label { Font = new Font(FontFamilies.Monospace, 12, FontStyle.Bold), Wrap = WrapMode.Word };
        hint = new Label { Wrap = WrapMode.Word, TextColor = Colors.DimGray };
        Content = new StackLayout
        {
            Spacing = 10,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Items =
            {
                new Label { Text = "Input monitor. Keep Run off while testing." },
                device, rates, sticks, buttons, hint,
            },
        };
        timer = new UITimer { Interval = 0.05 };
        timer.Elapsed += (_, _) => Refresh();
        Shown += (_, _) => timer.Start();
        Closed += (_, _) =>
        {
            timer.Stop();
            ownReader?.Dispose();
            ownReader = null;
            if (open == this) open = null;
        };
    }

    public static void ShowFor(TeleopComponent owner)
    {
        if (open is not null)
        {
            open.BringToFront();
            return;
        }
        open = new ControllerTestWindow(owner) { Owner = Rhino.UI.RhinoEtoApp.MainWindow };
        open.Show();
    }

    IPadSource Source()
    {
        var session = owner.Session;
        if (session is not null)
        {
            ownReader?.Dispose();
            ownReader = null;
            return session.Pad;
        }
        if (ownReader is null)
        {
            ownReader = new PadReader();
            ownReader.Start();
        }
        return ownReader;
    }

    void Refresh()
    {
        if (owner.Session != null) { Close(); return; }
        var c = CultureInfo.InvariantCulture;
        var pad = Source();
        var st = pad.Stats;
        var p = pad.Latest;
        device.Text = pad.Device is { } d
            ? $"Device: {d}  ({d.VendorId:X4}:{d.ProductId:X4}, {d.InputReportLength}-byte reports)"
            : "Device: " + (pad.LastError ?? "searching… connect the DualSense with a USB data cable or pair it over Bluetooth");
        rates.Text = string.Format(c, "Reports: {0:F0} /s, largest gap {1:F1} ms, age {2:F0} ms, accepted {3}, repeated {4}, rejected {5}",
            st.RateHz, st.MaxGapMs, double.IsFinite(st.AgeMs) ? st.AgeMs : -1, st.Accepted, st.Repeated, st.Rejected);
        if (p is null)
        {
            sticks.Text = "Sticks: -";
            buttons.Text = "Buttons: -";
        }
        else
        {
            sticks.Text = string.Format(c,
                "Left  x {0,6:+0.00;-0.00; 0.00}  y {1,6:+0.00;-0.00; 0.00}    Right x {2,6:+0.00;-0.00; 0.00}  y {3,6:+0.00;-0.00; 0.00}\n" +
                "D-pad x {4,2} y {5,2}    L2 {6:F2}  R2 {7:F2}    battery {8}",
                p.LeftX, p.LeftY, p.RightX, p.RightY, p.DpadX, p.DpadY, p.L2, p.R2,
                p.BatteryPercent is int b ? b + " %" : "-");
            var pressed = p.PressedButtons().Select(x => x.ToString()).ToList();
            buttons.Text = "Buttons: " + (pressed.Count > 0 ? string.Join("  ", pressed) : "(none)");
        }
        var hints = new List<string>();
        if (PadDevices.SteamRunning())
            hints.Add("Steam is running: it may turn the pad into mouse clicks in Rhino and react to PS. Close Steam while using the robot.");
        if (pad.Device?.Transport == PadTransport.Bluetooth)
            hints.Add("Bluetooth works with slightly more delay; use a USB cable for the real robot.");
        if (p?.BatteryPercent is < 20) hints.Add("Battery below 20 %: charge the controller.");
        hint.Text = string.Join("\n", hints);
    }
}
