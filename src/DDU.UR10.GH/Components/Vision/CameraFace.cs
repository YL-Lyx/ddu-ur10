using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using DDU.UR10.Vision;
using Grasshopper.GUI;
using Grasshopper.GUI.Canvas;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Attributes;

namespace DDU.UR10.GH.Components.Vision;

/// <summary>The picture area under the component: QR code and PIN until a phone sends pictures, then a live thumbnail.</summary>
public sealed partial class PhoneCameraComponent
{
    internal const int FaceWidth = 176;
    internal const int FaceHeight = 196;
    const int PictureHeight = 156;

    volatile bool _faceDirty;
    long _thumbTicks;
    Bitmap? _thumb;              // guarded by _faceGate
    string? _qrUrl;
    Bitmap? _qr;                 // guarded by _faceGate
    readonly object _faceGate = new();

    /// <summary>Background thread: decodes a small copy of the frame for the face, at most 8 times a second.</summary>
    void UpdateThumbnail(CameraFrame frame)
    {
        long now = System.Diagnostics.Stopwatch.GetTimestamp();
        if ((now - _thumbTicks) * 8 < System.Diagnostics.Stopwatch.Frequency) return;
        _thumbTicks = now;
        try
        {
            using var stream = new MemoryStream(frame.Jpeg, writable: false);
            using var image = Image.FromStream(stream, useEmbeddedColorManagement: false, validateImageData: false);
            double scale = Math.Min((double)FaceWidth * 2 / image.Width, (double)PictureHeight * 2 / image.Height);
            int w = Math.Max(1, (int)(image.Width * scale)), h = Math.Max(1, (int)(image.Height * scale));
            var thumb = new Bitmap(w, h, PixelFormat.Format24bppRgb);
            using (var g = Graphics.FromImage(thumb))
            {
                g.InterpolationMode = InterpolationMode.Bilinear;
                g.DrawImage(image, 0, 0, w, h);
            }
            Bitmap? old;
            lock (_faceGate)
            {
                old = _thumb;
                _thumb = thumb;
            }
            old?.Dispose();
            _faceDirty = true;
        }
        catch (Exception e)
        {
            VisionLog.Write("Thumbnail: " + e.Message);
        }
    }

    void ClearFace()
    {
        lock (_faceGate)
        {
            _thumb?.Dispose();
            _thumb = null;
        }
    }

    /// <summary>The pairing URL the face shows (the chosen network adapter), or null.</summary>
    internal (string Url, string Adapter)? FaceUrl
    {
        get
        {
            var urls = _hub?.PairingUrls;
            if (urls is null || urls.Count == 0) return null;
            return urls[Math.Clamp(_adapter, 0, urls.Count - 1)];
        }
    }

    /// <summary>UI thread: draws the face into <paramref name="r"/>.</summary>
    internal void DrawFace(Graphics g, RectangleF r)
    {
        using var background = new SolidBrush(Color.White);
        using var border = new Pen(Color.FromArgb(90, 0, 0, 0));
        g.FillRectangle(background, r);
        g.DrawRectangle(border, r.X, r.Y, r.Width, r.Height);
        var picture = new RectangleF(r.X + 4, r.Y + 4, r.Width - 8, PictureHeight);
        var font = GH_FontServer.Small;
        using var dark = new SolidBrush(Color.FromArgb(40, 40, 40));
        using var grey = new SolidBrush(Color.FromArgb(110, 110, 110));
        var center = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter };
        var line1 = new RectangleF(r.X + 2, picture.Bottom + 3, r.Width - 4, 16);
        var line2 = new RectangleF(r.X + 2, line1.Bottom, r.Width - 4, 16);

        var hub = _hub;
        if (hub is null)
        {
            g.DrawString("Camera off", GH_FontServer.Standard, grey, picture, center);
            return;
        }

        var stage = hub.Stage;
        bool showPicture = stage is HubStage.Live or HubStage.Stopped;
        lock (_faceGate)
        {
            if (showPicture && _thumb is not null)
            {
                DrawFitted(g, _thumb, picture, stage == HubStage.Stopped);
            }
            else if (FaceUrl is { } u)
            {
                if (_qr is null || _qrUrl != u.Url)
                {
                    _qr?.Dispose();
                    _qr = QrCode.Encode(u.Url).ToBitmap(moduleSize: 1, border: 2);
                    _qrUrl = u.Url;
                }
                float side = Math.Min(picture.Width, picture.Height);
                var square = new RectangleF(picture.X + (picture.Width - side) / 2, picture.Y + (picture.Height - side) / 2, side, side);
                var mode = g.InterpolationMode;
                var offset = g.PixelOffsetMode;
                g.InterpolationMode = InterpolationMode.NearestNeighbor;
                g.PixelOffsetMode = PixelOffsetMode.Half;
                g.DrawImage(_qr, square);
                g.InterpolationMode = mode;
                g.PixelOffsetMode = offset;
            }
            else
            {
                g.DrawString(ShortStatus(hub), GH_FontServer.Standard, grey, picture, center);
            }
        }

        if (showPicture)
        {
            g.DrawString(ShortStatus(hub), font, dark, line1, center);
            g.DrawString(stage == HubStage.Live
                ? string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{hub.LagMs:0} ms · {hub.Latest?.Width}x{hub.Latest?.Height}")
                : "keep the page in front", font, grey, line2, center);
        }
        else
        {
            g.DrawString("PIN " + FormatPin(hub.Pin), GH_FontServer.StandardBold, dark, line1, center);
            g.DrawString(ShortStatus(hub) + (FaceUrl is { } fu ? " · " + fu.Adapter : ""), font, grey, line2, center);
        }
    }

    static void DrawFitted(Graphics g, Image image, RectangleF box, bool faded)
    {
        float scale = Math.Min(box.Width / image.Width, box.Height / image.Height);
        float w = image.Width * scale, h = image.Height * scale;
        var target = new RectangleF(box.X + (box.Width - w) / 2, box.Y + (box.Height - h) / 2, w, h);
        if (!faded)
        {
            g.DrawImage(image, target);
            return;
        }
        var matrix = new ColorMatrix { Matrix33 = 0.35f };
        using var attributes = new ImageAttributes();
        attributes.SetColorMatrix(matrix);
        g.DrawImage(image, Rectangle.Round(target), 0, 0, image.Width, image.Height, GraphicsUnit.Pixel, attributes);
    }
}

/// <summary>Component attributes with the face below the usual body.</summary>
internal sealed class CameraAttributes(PhoneCameraComponent owner) : GH_ComponentAttributes(owner)
{
    RectangleF _face;

    new PhoneCameraComponent Owner => (PhoneCameraComponent)base.Owner;

    protected override void Layout()
    {
        Pivot = GH_Convert.ToPoint(Pivot);
        RectangleF box = LayoutComponentBox(Owner);
        LayoutInputParams(Owner, box);
        LayoutOutputParams(Owner, box);
        RectangleF bounds = LayoutBounds(Owner, box);
        float needed = PhoneCameraComponent.FaceWidth + 8;
        if (bounds.Width < needed)
        {
            float extra = needed - bounds.Width;
            box = new RectangleF(box.X - extra / 2, box.Y, box.Width + extra, box.Height);
            LayoutInputParams(Owner, box);
            LayoutOutputParams(Owner, box);
            bounds = LayoutBounds(Owner, box);
        }
        m_innerBounds = box;
        _face = new RectangleF(bounds.X + (bounds.Width - PhoneCameraComponent.FaceWidth) / 2, bounds.Bottom + 2,
            PhoneCameraComponent.FaceWidth, PhoneCameraComponent.FaceHeight);
        bounds.Height += PhoneCameraComponent.FaceHeight + 6;
        Bounds = bounds;
    }

    protected override void Render(GH_Canvas canvas, Graphics graphics, GH_CanvasChannel channel)
    {
        base.Render(canvas, graphics, channel);
        if (channel != GH_CanvasChannel.Objects) return;
        try
        {
            Owner.DrawFace(graphics, _face);
        }
        catch (Exception e)
        {
            DDU.UR10.Vision.VisionLog.Write("Drawing the camera face: " + e.Message);
        }
    }

    public override GH_ObjectResponse RespondToMouseDoubleClick(GH_Canvas sender, GH_CanvasMouseEvent e)
    {
        if (_face.Contains(e.CanvasLocation))
        {
            PairingWindow.ShowFor(Owner);
            return GH_ObjectResponse.Handled;
        }
        return base.RespondToMouseDoubleClick(sender, e);
    }
}
