using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace DDU.UR10.Vision.Perception;

/// <summary>
/// The CLIP byte-level BPE tokenizer as OWLv2 uses it (tokenizer.json of the model): NFC, whitespace collapsed,
/// lower case; split by CLIP's pattern; bytes mapped to unicode; BPE with the "&lt;/w&gt;" end-of-word suffix;
/// &lt;|startoftext|&gt; ... &lt;|endoftext|&gt;, padded with "!" to the model's length (16).
/// </summary>
public sealed class ClipTokenizer
{
    static readonly Regex Pattern = new(@"'s|'t|'re|'ve|'m|'ll|'d|[\p{L}]+|[\p{N}]|[^\s\p{L}\p{N}]+", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    static readonly Regex Spaces = new(@"\s+", RegexOptions.Compiled);

    readonly Dictionary<string, int> _vocab;
    readonly Dictionary<(string, string), int> _ranks = new();
    readonly Dictionary<string, string[]> _cache = new();
    readonly char[] _byteToChar = new char[256];

    public int Bos { get; }
    public int Eos { get; }
    public int Pad { get; }
    public int Length { get; }

    public ClipTokenizer(string vocabJson, string mergesTxt, int length = 16)
    {
        _vocab = JsonSerializer.Deserialize<Dictionary<string, int>>(File.ReadAllText(vocabJson))
            ?? throw new InvalidDataException("vocab.json is empty.");
        int rank = 0;
        foreach (var line in File.ReadLines(mergesTxt))
        {
            if (line.StartsWith("#version", StringComparison.Ordinal) || line.Length == 0) continue;
            int sp = line.IndexOf(' ');
            if (sp <= 0) continue;
            _ranks.TryAdd((line[..sp], line[(sp + 1)..]), rank++);
        }
        // GPT-2 bytes_to_unicode
        var bs = new List<int>();
        for (int b = '!'; b <= '~'; b++) bs.Add(b);
        for (int b = 0xA1; b <= 0xAC; b++) bs.Add(b);
        for (int b = 0xAE; b <= 0xFF; b++) bs.Add(b);
        var cs = new List<int>(bs);
        int n = 0;
        for (int b = 0; b < 256; b++)
            if (!bs.Contains(b)) { bs.Add(b); cs.Add(256 + n++); }
        for (int i = 0; i < bs.Count; i++) _byteToChar[bs[i]] = (char)cs[i];
        Bos = _vocab["<|startoftext|>"];
        Eos = _vocab["<|endoftext|>"];
        Pad = _vocab.TryGetValue("!", out int p) ? p : 0;
        Length = length;
    }

    /// <summary>Token ids and attention mask, both <see cref="Length"/> long (truncated, then padded).</summary>
    public (long[] Ids, long[] Mask) Encode(string text)
    {
        var ids = new List<long> { Bos };
        text = Spaces.Replace(text.Normalize(NormalizationForm.FormC), " ").Trim().ToLowerInvariant();
        foreach (Match m in Pattern.Matches(text))
        {
            var bytes = Encoding.UTF8.GetBytes(m.Value);
            var word = new string(bytes.Select(b => _byteToChar[b]).ToArray());
            foreach (var piece in Bpe(word))
                ids.Add(_vocab.TryGetValue(piece, out int id) ? id : Eos);
        }
        if (ids.Count > Length - 1) ids.RemoveRange(Length - 1, ids.Count - (Length - 1));
        ids.Add(Eos);
        var mask = new long[Length];
        var result = new long[Length];
        for (int i = 0; i < Length; i++)
        {
            result[i] = i < ids.Count ? ids[i] : Pad;
            mask[i] = i < ids.Count ? 1 : 0;
        }
        return (result, mask);
    }

    string[] Bpe(string token)
    {
        if (_cache.TryGetValue(token, out var cached)) return cached;
        var word = token.Select(c => c.ToString()).ToList();
        word[^1] += "</w>";
        while (word.Count > 1)
        {
            int best = int.MaxValue, at = -1;
            for (int i = 0; i < word.Count - 1; i++)
                if (_ranks.TryGetValue((word[i], word[i + 1]), out int r) && r < best) { best = r; at = i; }
            if (at < 0) break;
            var (a, b) = (word[at], word[at + 1]);
            var merged = new List<string>(word.Count);
            for (int i = 0; i < word.Count; i++)
            {
                if (i < word.Count - 1 && word[i] == a && word[i + 1] == b) { merged.Add(a + b); i++; }
                else merged.Add(word[i]);
            }
            word = merged;
        }
        var result = word.ToArray();
        _cache[token] = result;
        return result;
    }
}
