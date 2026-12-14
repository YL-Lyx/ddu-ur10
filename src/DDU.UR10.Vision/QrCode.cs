using System.Drawing;
using System.Drawing.Imaging;
using System.Text;

namespace DDU.UR10.Vision;

/// <summary>
/// QR code encoder (ISO/IEC 18004), byte mode only, versions 1 to 10.
/// Enough for pairing URLs (about 60 characters fit in version 4 at level M).
/// </summary>
public sealed class QrCode
{
    /// <summary>Error correction level.</summary>
    public enum Ecc { L = 0, M = 1, Q = 2, H = 3 }

    /// <summary>Highest version this encoder supports.</summary>
    public const int MaxVersion = 10;

    // Format-information bits of each level, in the order L, M, Q, H.
    private static readonly int[] FormatBitsOfLevel = { 1, 0, 3, 2 };

    // Error correction codewords per block, [level, version] (ISO/IEC 18004 table 9).
    private static readonly int[,] EccPerBlock =
    {
        { 0, 7, 10, 15, 20, 26, 18, 20, 24, 30, 18 },
        { 0, 10, 16, 26, 18, 24, 16, 18, 22, 22, 26 },
        { 0, 13, 22, 18, 26, 18, 24, 18, 22, 20, 24 },
        { 0, 17, 28, 22, 16, 22, 28, 26, 26, 24, 28 },
    };

    // Number of error correction blocks, [level, version].
    private static readonly int[,] BlockCount =
    {
        { 0, 1, 1, 1, 1, 1, 2, 2, 2, 2, 4 },
        { 0, 1, 1, 1, 2, 2, 4, 4, 4, 5, 5 },
        { 0, 1, 1, 2, 2, 4, 4, 6, 6, 8, 8 },
        { 0, 1, 1, 2, 4, 4, 4, 5, 6, 8, 8 },
    };

    // Alignment pattern centre coordinates per version (ISO/IEC 18004 annex E).
    private static readonly int[][] AlignmentCentres =
    {
        Array.Empty<int>(), Array.Empty<int>(),
        new[] { 6, 18 }, new[] { 6, 22 }, new[] { 6, 26 }, new[] { 6, 30 }, new[] { 6, 34 },
        new[] { 6, 22, 38 }, new[] { 6, 24, 42 }, new[] { 6, 26, 46 }, new[] { 6, 28, 50 },
    };

    private readonly bool[,] _dark;      // [row, column]
    private readonly bool[,] _function;  // finder, timing, alignment, format and version modules
    private readonly Ecc _ecc;

    /// <summary>QR version, 1 to 10.</summary>
    public int Version { get; }

    /// <summary>Modules per side.</summary>
    public int Size { get; }

    /// <summary>Mask pattern used, 0 to 7.</summary>
    public int Mask { get; private set; }

    /// <summary>True if the module at (row, column) is dark.</summary>
    public bool this[int row, int column] => _dark[row, column];

    private QrCode(int version, Ecc ecc)
    {
        Version = version;
        Size = 4 * version + 17;
        _ecc = ecc;
        _dark = new bool[Size, Size];
        _function = new bool[Size, Size];
    }

    /// <summary>Encodes UTF-8 text. <paramref name="mask"/> = -1 chooses the mask with the lowest penalty.</summary>
    public static QrCode Encode(string text, Ecc ecc = Ecc.M, int mask = -1) =>
        Encode(Encoding.UTF8.GetBytes(text), ecc, mask);

    /// <summary>Encodes bytes in byte mode, using the smallest version that fits.</summary>
    public static QrCode Encode(byte[] data, Ecc ecc = Ecc.M, int mask = -1)
    {
        ArgumentNullException.ThrowIfNull(data);
        if (mask < -1 || mask > 7) throw new ArgumentOutOfRangeException(nameof(mask));
        int version = 1;
        while (true)
        {
            if (version > MaxVersion)
                throw new ArgumentException($"{data.Length} bytes do not fit in a QR code of version {MaxVersion}.");
            int countBits = version < 10 ? 8 : 16;
            if (4 + countBits + data.Length * 8 <= DataCodewords(version, ecc) * 8) break;
            version++;
        }

        var qr = new QrCode(version, ecc);
        qr.DrawFunctionPatterns();
        qr.DrawCodewords(qr.AddErrorCorrection(qr.DataCodewordsFor(data)));
        qr.ApplyBestMask(mask);
        return qr;
    }

    // ------------------------------------------------------------------ capacity

    private static int RawDataModules(int version)
    {
        int result = (16 * version + 128) * version + 64;
        if (version >= 2)
        {
            int n = version / 7 + 2;
            result -= (25 * n - 10) * n - 55;
            if (version >= 7) result -= 36;
        }
        return result;
    }

    private static int DataCodewords(int version, Ecc ecc) =>
        RawDataModules(version) / 8 - EccPerBlock[(int)ecc, version] * BlockCount[(int)ecc, version];

    // ------------------------------------------------------------------ data

    private byte[] DataCodewordsFor(byte[] data)
    {
        var bits = new List<bool>();
        void Put(int value, int length)
        {
            for (int i = length - 1; i >= 0; i--) bits.Add(((value >> i) & 1) != 0);
        }

        Put(0b0100, 4);                                   // byte mode
        Put(data.Length, Version < 10 ? 8 : 16);
        foreach (byte b in data) Put(b, 8);
        int capacity = DataCodewords(Version, _ecc) * 8;
        Put(0, Math.Min(4, capacity - bits.Count));       // terminator
        Put(0, (8 - bits.Count % 8) % 8);                 // byte boundary
        for (int pad = 0xEC; bits.Count < capacity; pad ^= 0xEC ^ 0x11) Put(pad, 8);

        var bytes = new byte[bits.Count / 8];
        for (int i = 0; i < bits.Count; i++)
            if (bits[i]) bytes[i >> 3] |= (byte)(0x80 >> (i & 7));
        return bytes;
    }

    private byte[] AddErrorCorrection(byte[] data)
    {
        int blocks = BlockCount[(int)_ecc, Version];
        int eccLength = EccPerBlock[(int)_ecc, Version];
        int raw = RawDataModules(Version) / 8;
        int shortBlocks = blocks - raw % blocks;
        int shortLength = raw / blocks;
        byte[] generator = ReedSolomonGenerator(eccLength);

        var dataBlocks = new List<byte[]>();
        var eccBlocks = new List<byte[]>();
        int offset = 0;
        for (int i = 0; i < blocks; i++)
        {
            int length = shortLength - eccLength + (i < shortBlocks ? 0 : 1);
            byte[] block = data.AsSpan(offset, length).ToArray();
            offset += length;
            dataBlocks.Add(block);
            eccBlocks.Add(ReedSolomonRemainder(block, generator));
        }

        var result = new List<byte>(raw);
        int longest = dataBlocks.Max(b => b.Length);
        for (int i = 0; i < longest; i++)
            foreach (byte[] block in dataBlocks)
                if (i < block.Length) result.Add(block[i]);
        for (int i = 0; i < eccLength; i++)
            foreach (byte[] block in eccBlocks) result.Add(block[i]);
        return result.ToArray();
    }

    private static byte GfMultiply(byte x, byte y)
    {
        int z = 0;
        for (int i = 7; i >= 0; i--)
        {
            z = (z << 1) ^ ((z >> 7) * 0x11D);
            if (((y >> i) & 1) != 0) z ^= x;
        }
        return (byte)z;
    }

    /// <summary>Coefficients of (x + a^0)(x + a^1)...(x + a^(n-1)), highest degree first.</summary>
    private static byte[] ReedSolomonGenerator(int degree)
    {
        byte[] poly = { 1 };
        byte root = 1;
        for (int i = 0; i < degree; i++)
        {
            var next = new byte[poly.Length + 1];
            for (int j = 0; j < next.Length; j++)
            {
                byte a = j < poly.Length ? poly[j] : (byte)0;
                byte b = j >= 1 ? GfMultiply(poly[j - 1], root) : (byte)0;
                next[j] = (byte)(a ^ b);
            }
            poly = next;
            root = GfMultiply(root, 2);
        }
        return poly;
    }

    private static byte[] ReedSolomonRemainder(byte[] data, byte[] generator)
    {
        int n = generator.Length - 1;
        var remainder = new byte[n];
        foreach (byte b in data)
        {
            byte factor = (byte)(b ^ remainder[0]);
            Array.Copy(remainder, 1, remainder, 0, n - 1);
            remainder[n - 1] = 0;
            for (int j = 0; j < n; j++) remainder[j] ^= GfMultiply(generator[j + 1], factor);
        }
        return remainder;
    }

    // ------------------------------------------------------------------ matrix

    private void SetFunction(int row, int column, bool dark)
    {
        _dark[row, column] = dark;
        _function[row, column] = true;
    }

    private void DrawFunctionPatterns()
    {
        for (int i = 0; i < Size; i++)
        {
            SetFunction(6, i, i % 2 == 0);
            SetFunction(i, 6, i % 2 == 0);
        }

        DrawFinder(3, 3);
        DrawFinder(3, Size - 4);
        DrawFinder(Size - 4, 3);

        int[] centres = AlignmentCentres[Version];
        int last = centres.Length - 1;
        for (int i = 0; i < centres.Length; i++)
        for (int j = 0; j < centres.Length; j++)
        {
            bool nearFinder = (i == 0 && j == 0) || (i == 0 && j == last) || (i == last && j == 0);
            if (!nearFinder) DrawAlignment(centres[i], centres[j]);
        }

        DrawFormatBits(0);   // reserves the format areas; redrawn once the mask is known
        DrawVersionBits();
    }

    private void DrawFinder(int row, int column)
    {
        for (int dy = -4; dy <= 4; dy++)
        for (int dx = -4; dx <= 4; dx++)
        {
            int r = row + dy, c = column + dx;
            if (r < 0 || r >= Size || c < 0 || c >= Size) continue;
            int distance = Math.Max(Math.Abs(dx), Math.Abs(dy));
            SetFunction(r, c, distance != 2 && distance != 4);
        }
    }

    private void DrawAlignment(int row, int column)
    {
        for (int dy = -2; dy <= 2; dy++)
        for (int dx = -2; dx <= 2; dx++)
            SetFunction(row + dy, column + dx, Math.Max(Math.Abs(dx), Math.Abs(dy)) != 1);
    }

    private void DrawFormatBits(int mask)
    {
        int data = FormatBitsOfLevel[(int)_ecc] << 3 | mask;
        int remainder = data;
        for (int i = 0; i < 10; i++) remainder = (remainder << 1) ^ ((remainder >> 9) * 0x537);
        int bits = (data << 10 | remainder) ^ 0x5412;
        bool Bit(int i) => ((bits >> i) & 1) != 0;

        for (int i = 0; i <= 5; i++) SetFunction(i, 8, Bit(i));
        SetFunction(7, 8, Bit(6));
        SetFunction(8, 8, Bit(7));
        SetFunction(8, 7, Bit(8));
        for (int i = 9; i < 15; i++) SetFunction(8, 14 - i, Bit(i));

        for (int i = 0; i < 8; i++) SetFunction(8, Size - 1 - i, Bit(i));
        for (int i = 8; i < 15; i++) SetFunction(Size - 15 + i, 8, Bit(i));
        SetFunction(Size - 8, 8, true);   // the dark module
    }

    private void DrawVersionBits()
    {
        if (Version < 7) return;
        int remainder = Version;
        for (int i = 0; i < 12; i++) remainder = (remainder << 1) ^ ((remainder >> 11) * 0x1F25);
        int bits = Version << 12 | remainder;
        for (int i = 0; i < 18; i++)
        {
            bool dark = ((bits >> i) & 1) != 0;
            int a = Size - 11 + i % 3, b = i / 3;
            SetFunction(b, a, dark);
            SetFunction(a, b, dark);
        }
    }

    private void DrawCodewords(byte[] codewords)
    {
        int bit = 0, total = codewords.Length * 8;
        for (int right = Size - 1; right >= 1; right -= 2)
        {
            if (right == 6) right = 5;   // skip the vertical timing column
            bool upward = ((right + 1) & 2) == 0;
            for (int step = 0; step < Size; step++)
            for (int j = 0; j < 2; j++)
            {
                int column = right - j;
                int row = upward ? Size - 1 - step : step;
                if (_function[row, column]) continue;
                if (bit < total)
                {
                    _dark[row, column] = ((codewords[bit >> 3] >> (7 - (bit & 7))) & 1) != 0;
                    bit++;
                }
            }
        }
    }

    // ------------------------------------------------------------------ masking

    private static bool MaskHits(int mask, int row, int column) => mask switch
    {
        0 => (row + column) % 2 == 0,
        1 => row % 2 == 0,
        2 => column % 3 == 0,
        3 => (row + column) % 3 == 0,
        4 => (row / 2 + column / 3) % 2 == 0,
        5 => row * column % 2 + row * column % 3 == 0,
        6 => (row * column % 2 + row * column % 3) % 2 == 0,
        _ => ((row + column) % 2 + row * column % 3) % 2 == 0,
    };

    private void ToggleMask(int mask)
    {
        for (int r = 0; r < Size; r++)
        for (int c = 0; c < Size; c++)
            if (!_function[r, c] && MaskHits(mask, r, c)) _dark[r, c] = !_dark[r, c];
    }

    private void ApplyBestMask(int mask)
    {
        if (mask < 0)
        {
            long best = long.MaxValue;
            for (int m = 0; m < 8; m++)
            {
                ToggleMask(m);
                DrawFormatBits(m);
                long penalty = Penalty();
                if (penalty < best)
                {
                    best = penalty;
                    mask = m;
                }
                ToggleMask(m);
            }
        }
        ToggleMask(mask);
        DrawFormatBits(mask);
        Mask = mask;
    }

    /// <summary>Penalty score of ISO/IEC 18004 section 7.8.3 (lower is better).</summary>
    private long Penalty()
    {
        long penalty = 0;
        bool At(int a, int b, bool rows) => rows ? _dark[a, b] : _dark[b, a];

        foreach (bool rows in new[] { true, false })
        {
            for (int a = 0; a < Size; a++)
            {
                int run = 1;
                for (int b = 1; b <= Size; b++)
                {
                    if (b < Size && At(a, b, rows) == At(a, b - 1, rows))
                    {
                        run++;
                        continue;
                    }
                    if (run >= 5) penalty += 3 + (run - 5);
                    run = 1;
                }

                for (int b = 0; b + 11 <= Size; b++)
                {
                    bool core = At(a, b + 4, rows) && !At(a, b + 5, rows) && At(a, b + 6, rows) &&
                                At(a, b + 7, rows) && At(a, b + 8, rows) && !At(a, b + 9, rows) && At(a, b + 10, rows);
                    bool lightBefore = !At(a, b, rows) && !At(a, b + 1, rows) && !At(a, b + 2, rows) && !At(a, b + 3, rows);
                    if (core && lightBefore) penalty += 40;

                    bool core2 = At(a, b, rows) && !At(a, b + 1, rows) && At(a, b + 2, rows) && At(a, b + 3, rows) &&
                                 At(a, b + 4, rows) && !At(a, b + 5, rows) && At(a, b + 6, rows);
                    bool lightAfter = !At(a, b + 7, rows) && !At(a, b + 8, rows) && !At(a, b + 9, rows) && !At(a, b + 10, rows);
                    if (core2 && lightAfter) penalty += 40;
                }
            }
        }

        for (int r = 0; r + 1 < Size; r++)
        for (int c = 0; c + 1 < Size; c++)
        {
            bool d = _dark[r, c];
            if (d == _dark[r, c + 1] && d == _dark[r + 1, c] && d == _dark[r + 1, c + 1]) penalty += 3;
        }

        int dark = 0;
        foreach (bool d in _dark) if (d) dark++;
        int total = Size * Size;
        int percent = dark * 100 / total;
        penalty += 10 * (Math.Abs(percent - 50) / 5);
        return penalty;
    }

    // ------------------------------------------------------------------ output

    /// <summary>SVG with one path of unit squares; <paramref name="border"/> light modules around.</summary>
    public string ToSvg(int border = 2)
    {
        int n = Size + 2 * border;
        var sb = new StringBuilder();
        sb.Append(FormattableString.Invariant(
            $"<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 {n} {n}\" shape-rendering=\"crispEdges\">"));
        sb.Append(FormattableString.Invariant($"<rect width=\"{n}\" height=\"{n}\" fill=\"#fff\"/><path fill=\"#000\" d=\""));
        for (int r = 0; r < Size; r++)
        for (int c = 0; c < Size; c++)
            if (_dark[r, c]) sb.Append(FormattableString.Invariant($"M{c + border},{r + border}h1v1h-1z"));
        sb.Append("\"/></svg>");
        return sb.ToString();
    }

    /// <summary>Black on white bitmap, <paramref name="moduleSize"/> pixels per module.</summary>
    public Bitmap ToBitmap(int moduleSize = 8, int border = 2)
    {
        int n = (Size + 2 * border) * moduleSize;
        var bitmap = new Bitmap(n, n, PixelFormat.Format24bppRgb);
        using (var g = Graphics.FromImage(bitmap))
        {
            g.Clear(Color.White);
            for (int r = 0; r < Size; r++)
            for (int c = 0; c < Size; c++)
                if (_dark[r, c])
                    g.FillRectangle(Brushes.Black, (c + border) * moduleSize, (r + border) * moduleSize, moduleSize, moduleSize);
        }
        return bitmap;
    }

    /// <summary>Rows of '1' (dark) and '0' (light), no border. Used by the tests.</summary>
    public string ToBitString()
    {
        var sb = new StringBuilder();
        for (int r = 0; r < Size; r++)
        {
            for (int c = 0; c < Size; c++) sb.Append(_dark[r, c] ? '1' : '0');
            sb.Append('\n');
        }
        return sb.ToString();
    }

    /// <summary>Text drawing with half blocks for a console with a dark background (light modules are drawn).</summary>
    public string ToConsoleText(int border = 2)
    {
        bool Light(int r, int c) =>
            r < border || c < border || r >= Size + border || c >= Size + border || !_dark[r - border, c - border];
        int n = Size + 2 * border;
        var sb = new StringBuilder();
        for (int r = 0; r < n; r += 2)
        {
            for (int c = 0; c < n; c++)
            {
                bool top = Light(r, c), bottom = r + 1 < n && Light(r + 1, c);
                sb.Append(top && bottom ? '█' : top ? '▀' : bottom ? '▄' : ' ');
            }
            sb.Append('\n');
        }
        return sb.ToString();
    }
}
