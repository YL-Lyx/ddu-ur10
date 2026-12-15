using System.Globalization;
using System.Text;
using DDU.UR10.Vision.Geometry;

namespace DDU.UR10.Vision.Calibration;

/// <summary>
/// The calibration board: a ChArUco board of 7 x 5 squares (ArUco 5x5 dictionary, markers 0.7 of a square), printed from
/// the PDF this plugin writes, so only the square's measured size is needed. Board frame as OpenCV's: origin at the
/// board's top-left corner as printed, X right, Y down, Z into the table.
/// </summary>
public static class CharucoTarget
{
    public const int SquaresX = 7, SquaresY = 5, Dictionary = OpenCvHost.Aruco5x5_100;

    /// <summary>Marker side per square side: 7 marker cells (5 data bits and the border) on a square of 10 cells.</summary>
    public const double MarkerRatio = 0.7;

    /// <summary>Square side printed by <see cref="Pdf"/> on A4, metres.</summary>
    public const double PrintedSquare = 0.035;

    public static int CornerCount => (SquaresX - 1) * (SquaresY - 1);

    /// <summary>Chessboard corner <paramref name="id"/> in the board frame, metres.</summary>
    public static V3 Corner(int id, double square) =>
        new((id % (SquaresX - 1) + 1) * square, (id / (SquaresX - 1) + 1) * square, 0);

    /// <summary>Corners found in an encoded picture: pixels and ids.</summary>
    public static (float[] Pixels, int[] Ids) Detect(byte[] encoded, double square) =>
        OpenCvHost.DetectBoard(encoded, SquaresX, SquaresY, (float)square, (float)(square * MarkerRatio), Dictionary);

    /// <summary>The board as black and white cells, 20 per square: true = black. Row-major, (20 SquaresX) x (20 SquaresY).</summary>
    public static (bool[] Black, int Width, int Height) Cells()
    {
        int w = SquaresX * 20, h = SquaresY * 20;
        var g = OpenCvHost.BoardImage(SquaresX, SquaresY, 1f, (float)MarkerRatio, Dictionary, w, h);
        return (g.Select(v => v < 128).ToArray(), w, h);
    }

    /// <summary>A one-page A4 landscape PDF of the board at <see cref="PrintedSquare"/>, with how to print and measure it.</summary>
    public static byte[] Pdf()
    {
        var (black, w, h) = Cells();
        double cell = PrintedSquare * 1000 / 20;   // mm
        double bw = w * cell, bh = h * cell;
        var page = new PdfWriter.Page(297, 210);
        double x0 = (297 - bw) / 2, y0 = (210 - bh) / 2 + 6;
        page.Cells(black, w, h, x0, y0, cell);
        page.Text(x0, y0 - 8, 9, FormattableString.Invariant($"DDU UR10 calibration board: ChArUco {SquaresX} x {SquaresY}, ArUco 5x5, square {PrintedSquare * 1000:0} mm, marker {PrintedSquare * 1000 * MarkerRatio:0.#} mm."));
        page.Text(x0, y0 + bh + 6, 8, "Print at 100 % (no fit to page). Glue it flat on a stiff board. Measure one square with calipers over several squares and give that size to Calibrate Camera.");
        page.Text(x0, y0 + bh + 11, 8, "Fix the board on the table so it does not move during the calibration.");
        return PdfWriter.Write([page]);
    }

    /// <summary>PDF pages of AprilTags (36h11) for Measure Work Surface: <paramref name="count"/> tags of
    /// <paramref name="tagSizeM"/> (the black square), with their ids and cut lines, on A4 portrait.</summary>
    public static byte[] TagsPdf(int count = 24, double tagSizeM = 0.04)
    {
        int bits = OpenCvHost.MarkerBits(OpenCvHost.AprilTag36h11) + 2;
        double tag = tagSizeM * 1000, pitch = tag + 20;
        int cols = Math.Max(1, (int)((210 - 20) / pitch)), rows = Math.Max(1, (int)((297 - 30) / (pitch + 6)));
        var pages = new List<PdfWriter.Page>();
        for (int id = 0; id < count; id++)
        {
            int k = id % (cols * rows);
            if (k == 0)
            {
                var p = new PdfWriter.Page(210, 297);
                p.Text(10, 10, 9, FormattableString.Invariant($"DDU UR10 work surface tags: AprilTag 36h11, black square {tag:0.#} mm. Print at 100 %. Measure one black square and give it to Measure Work Surface as Tag Size."));
                p.Text(10, 15, 8, "Spread them flat over the work area (about 5 x 5, ids in any order); keep each tag's white border.");
                pages.Add(p);
            }
            var page = pages[^1];
            double cx = 10 + (k % cols) * pitch + pitch / 2, cy = 22 + (k / cols) * (pitch + 6) + pitch / 2;
            var img = OpenCvHost.MarkerImage(OpenCvHost.AprilTag36h11, id, bits);
            page.Cells(img.Select(v => v < 128).ToArray(), bits, bits, cx - tag / 2, cy - tag / 2, tag / bits);
            page.Rect(cx - pitch / 2, cy - pitch / 2, pitch, pitch, 0.2, 0.75);
            page.Text(cx - tag / 2, cy + tag / 2 + 5, 7, $"ID {id}");
        }
        return PdfWriter.Write(pages);
    }
}

/// <summary>A minimal PDF writer: filled cells, thin rectangles and Helvetica text, millimetres from the page's top-left.</summary>
public static class PdfWriter
{
    public sealed class Page(double widthMm, double heightMm)
    {
        public double Width { get; } = widthMm;
        public double Height { get; } = heightMm;
        internal readonly StringBuilder Content = new();

        static string F(double v) => v.ToString("0.###", CultureInfo.InvariantCulture);

        static double Pt(double mm) => mm * 72 / 25.4;

        /// <summary>Black cells of a row-major grid, each <paramref name="cell"/> mm, top-left at (x0, y0).</summary>
        public void Cells(bool[] black, int w, int h, double x0, double y0, double cell)
        {
            Content.Append("0 g\n");
            for (int y = 0; y < h; y++)
            {
                int x = 0;
                while (x < w)
                {
                    if (!black[y * w + x]) { x++; continue; }
                    int s = x;
                    while (x < w && black[y * w + x]) x++;
                    double px = Pt(x0 + s * cell), py = Pt(Height - (y0 + (y + 1) * cell));
                    // A hair wider than the cell so neighbouring rows print without white seams.
                    Content.Append($"{F(px)} {F(py - 0.01)} {F(Pt((x - s) * cell))} {F(Pt(cell) + 0.02)} re\n");
                }
            }
            Content.Append("f\n");
        }

        /// <summary>A thin grey rectangle outline (cut line).</summary>
        public void Rect(double x, double y, double w, double h, double lineMm, double grey) =>
            Content.Append($"{F(grey)} G {F(Pt(lineMm))} w {F(Pt(x))} {F(Pt(Height - y - h))} {F(Pt(w))} {F(Pt(h))} re S\n");

        /// <summary>Text with its baseline at (x, y).</summary>
        public void Text(double x, double y, double sizePt, string text)
        {
            string esc = text.Replace("\\", "\\\\").Replace("(", "\\(").Replace(")", "\\)");
            Content.Append($"0 g BT /F1 {F(sizePt)} Tf {F(Pt(x))} {F(Pt(Height - y))} Td ({esc}) Tj ET\n");
        }
    }

    public static byte[] Write(IReadOnlyList<Page> pages)
    {
        var ms = new MemoryStream();
        var offsets = new List<long>();
        void W(string s) { var b = Encoding.ASCII.GetBytes(s); ms.Write(b, 0, b.Length); }
        void Obj(string body) { offsets.Add(ms.Position); W($"{offsets.Count} 0 obj\n{body}\nendobj\n"); }
        W("%PDF-1.4\n");
        int n = pages.Count;
        // 1 catalog, 2 pages, 3 font, then a page and its content per page.
        Obj("<< /Type /Catalog /Pages 2 0 R >>");
        Obj($"<< /Type /Pages /Kids [{string.Join(" ", Enumerable.Range(0, n).Select(i => $"{4 + 2 * i} 0 R"))}] /Count {n} >>");
        Obj("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>");
        foreach (var p in pages)
        {
            string content = p.Content.ToString();
            double wPt = p.Width * 72 / 25.4, hPt = p.Height * 72 / 25.4;
            Obj(string.Create(CultureInfo.InvariantCulture,
                $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 {wPt:0.###} {hPt:0.###}] /Resources << /Font << /F1 3 0 R >> >> /Contents {offsets.Count + 2} 0 R >>"));
            Obj($"<< /Length {Encoding.ASCII.GetByteCount(content)} >>\nstream\n{content}endstream");
        }
        long xref = ms.Position;
        W($"xref\n0 {offsets.Count + 1}\n0000000000 65535 f \n");
        foreach (var o in offsets) W($"{o:D10} 00000 n \n");
        W($"trailer\n<< /Size {offsets.Count + 1} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");
        return ms.ToArray();
    }
}
