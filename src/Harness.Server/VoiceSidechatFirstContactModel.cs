using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.Tokenizers;

// Unicode category data below is derived from unicode_categories 0.1.1 (MIT option).
// Copyright (c) 2015 The unicode-categories Developers
// Permission is hereby granted, free of charge, to any person obtaining a copy
// of this software and associated documentation files (the "Software"), to deal
// in the Software without restriction, including without limitation the rights
// to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
// copies of the Software, and to permit persons to whom the Software is
// furnished to do so, subject to the following conditions:
// The above copyright notice and this permission notice shall be included in all
// copies or substantial portions of the Software.
// THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
// IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
// FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
// AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
// LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
// OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
// SOFTWARE.

/// <summary>The scoped MiniLM first-contact score. Dispose only after callers have joined.</summary>
internal sealed class VoiceSidechatFirstContactModel : IVoiceSidechatModel
{
    internal const string Revision = "c80a8b34256ea453093d612e3ac48d3d965a0c0a48c7906709af8b8e28461bf9";
    internal static readonly double Threshold = Sigmoid(4.176931381225586);
    private const string GraphFile = "model_quint8_avx2.onnx";
    private const string VocabularyFile = "vocab.txt";
    private const string VocabularyHash = "07eced375cec144d27c900241f3e339478dec958f92fddbc551f295c992038a3";
    private const string Query = "What does the most recent human utterance ask the named voice agent to say or do?";
    private const int MaxTokens = 512;
    private const int ClassificationId = 101;
    private const int SeparatorId = 102;
    private const int FramingCount = 3;
    private const int ContextTurns = 4;
    private const int LineCodePoints = 400;
    private static readonly (string Text, int Id)[] SpecialTokens =
    [
        ("[PAD]", 0), ("[UNK]", 100), ("[CLS]", ClassificationId), ("[SEP]", SeparatorId), ("[MASK]", 103),
    ];

    private readonly InferenceSession _model;
    private readonly WordPieceTokenizer _tokenizer;
    private readonly IReadOnlyList<int> _queryIds;

    internal sealed record ModelInput(string Passage, long[] Ids, long[] Mask, long[] TokenTypes);

    private VoiceSidechatFirstContactModel(InferenceSession model, WordPieceTokenizer tokenizer, IReadOnlyList<int> queryIds) =>
        (_model, _tokenizer, _queryIds) = (model, tokenizer, queryIds);

    internal static VoiceSidechatFirstContactModel Load(string directory)
    {
        var graph = Verify(directory, GraphFile, Revision);
        var vocab = Verify(directory, VocabularyFile, VocabularyHash);
        var tokenizer = WordPieceTokenizer.Create(vocab, new WordPieceOptions { MaxInputCharsPerWord = 100 });
        var queryIds = Encode(tokenizer, Query);
        using var options = new Microsoft.ML.OnnxRuntime.SessionOptions
        {
            IntraOpNumThreads = 1,
            InterOpNumThreads = 1,
            ExecutionMode = ExecutionMode.ORT_SEQUENTIAL,
            GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
        };
        return new(new InferenceSession(graph, options), tokenizer, queryIds);
    }

    private static string Verify(string directory, string name, string hash)
    {
        var path = Path.Combine(directory, name);
        using var file = File.OpenRead(path);
        if (!SHA256.HashData(file).AsSpan().SequenceEqual(Convert.FromHexString(hash)))
            throw new InvalidDataException($"Pinned first-contact artifact {name} failed digest verification.");
        return path;
    }

    internal ModelInput Project(VoiceSidechatRequest request)
    {
        var passage = Passage(request);
        var passageIds = Encode(_tokenizer, passage);
        // Match the evaluated tokenizer's only-second truncation. Its recent-first passage keeps the current turn
        // and the newest history when the pair exceeds the context limit, even if a word crosses that token boundary.
        var count = Math.Min(passageIds.Count, MaxTokens - _queryIds.Count - FramingCount);
        var ids = new long[_queryIds.Count + count + FramingCount];
        var mask = new long[ids.Length];
        Array.Fill(mask, 1L);
        var types = new long[ids.Length];
        ids[0] = ClassificationId;
        for (var i = 0; i < _queryIds.Count; i++)
            ids[i + 1] = _queryIds[i];
        ids[_queryIds.Count + 1] = SeparatorId;
        var start = _queryIds.Count + 2;
        for (var i = 0; i < count; i++)
            ids[start + i] = passageIds[i];
        ids[^1] = SeparatorId;
        types.AsSpan(start).Fill(1);
        return new(passage, ids, mask, types);
    }

    private static string Passage(VoiceSidechatRequest request)
    {
        var historyStart = Math.Max(0, request.History.Count - VoiceSidechatPolicy.HistoryLimit);
        var contextStart = Math.Max(historyStart, request.History.Count - ContextTurns);
        var aliases = new Dictionary<string, string>(StringComparer.Ordinal) { [request.Speaker] = "h1" };
        var newest = new string[request.History.Count - contextStart];
        for (var i = historyStart; i < request.History.Count; i++)
        {
            var turn = request.History[i];
            string actor;
            if (turn.Role == "agent") actor = "Voice agent";
            else if (!aliases.TryGetValue(turn.Speaker, out actor!))
            {
                actor = "h" + (aliases.Count + 1).ToString(CultureInfo.InvariantCulture);
                aliases.Add(turn.Speaker, actor);
            }
            // Older turns still establish the aliases used when the retained lines are rendered.
            if (i >= contextStart) newest[i - contextStart] = $"{actor}: {Clip(turn.Text)}";
        }

        var passage = new StringBuilder()
            .Append("Voice agent: ").Append(request.Agent).Append('\n')
            .Append("Current utterance from h1: ").Append(Clip(request.Utterance)).Append('\n')
            .Append("Earlier utterances, most recent first:");
        for (var i = newest.Length - 1; i >= 0; i--)
            passage.Append('\n').Append(newest[i]);
        return passage.ToString();
    }

    private static string Clip(string text) => PythonText.TakeCodePoints(PythonText.CollapseSpace(text), LineCodePoints);

    private static IReadOnlyList<int> Encode(WordPieceTokenizer tokenizer, string text)
    {
        // The frozen Hugging Face tokenizer preserves its five literal added tokens before normalization.
        // ML.NET's BERT preset removes header newlines and recomposes accents, so reuse only its WordPiece step.
        var result = new List<int>();
        for (var offset = 0; offset < text.Length;)
        {
            var end = text.Length;
            string? match = null;
            var id = 0;
            foreach (var (token, specialId) in SpecialTokens)
            {
                var start = text.IndexOf(token, offset, StringComparison.Ordinal);
                if (start < 0 || start >= end) continue;
                end = start;
                match = token;
                id = specialId;
            }
            AppendPieces(tokenizer, text.AsSpan(offset, end - offset), result);
            if (match is null) break;
            result.Add(id);
            offset = end + match.Length;
        }
        return result;
    }

    private static void AppendPieces(WordPieceTokenizer tokenizer, ReadOnlySpan<char> input, List<int> result)
    {
        if (input.IsEmpty) return;

        var clean = new StringBuilder(input.Length);
        foreach (var rune in input.EnumerateRunes())
        {
            if (rune.Value is '\t' or '\n' or '\r')
            {
                clean.Append(' ');
                continue;
            }
            if (rune.Value == 0xfffd || Contains(OldControl, rune.Value))
                continue;
            if (Rune.IsWhiteSpace(rune)) clean.Append(' ');
            else if (IsChineseCharacter(rune.Value)) clean.Append(' ').Append(rune.ToString()).Append(' ');
            else AppendRune(clean, rune);
        }

        var word = new StringBuilder();
        foreach (var rune in clean.ToString().Normalize(NormalizationForm.FormD).EnumerateRunes())
        {
            if (Contains(OldNonspacing, rune.Value)) continue;
            var isSpace = Rune.IsWhiteSpace(rune);
            if (isSpace || IsPunctuation(rune.Value))
            {
                WriteWord(tokenizer, word, result);
                if (!isSpace)
                    result.AddRange(tokenizer.EncodeToIds(rune.ToString(), considerPreTokenization: false, considerNormalization: false));
            }
            else AppendRune(word, Rune.ToLowerInvariant(rune));
        }
        WriteWord(tokenizer, word, result);
    }

    private static void WriteWord(WordPieceTokenizer tokenizer, StringBuilder word, List<int> result)
    {
        if (word.Length == 0) return;
        // The pinned vocabulary contains no supplementary code points. A word containing one cannot produce a
        // complete WordPiece decomposition, regardless of UTF-16 versus scalar-length limits in the tokenizer.
        result.AddRange(tokenizer.EncodeToIds(word.ToString(), considerPreTokenization: false, considerNormalization: false));
        word.Clear();
    }

    private static void AppendRune(StringBuilder builder, Rune rune)
    {
        Span<char> encoded = stackalloc char[2];
        builder.Append(encoded[..rune.EncodeToUtf16(encoded)]);
    }

    private static bool IsPunctuation(int value) => value is >= '!' and <= '/' or >= ':' and <= '@'
        or >= '[' and <= '`' or >= '{' and <= '~' || Contains(OldPunctuation, value);

    private static bool IsChineseCharacter(int value) => value is >= 0x3400 and <= 0x4dbf or >= 0x4e00 and <= 0x9fff
        or >= 0xf900 and <= 0xfaff or >= 0x20000 and <= 0x2a6df or >= 0x2a700 and <= 0x2b73f
        or >= 0x2b740 and <= 0x2b81f or >= 0x2b920 and <= 0x2ceaf or >= 0x2f800 and <= 0x2fa1f;

    public double Score(VoiceSidechatRequest request)
    {
        var input = Project(request);
        long[] shape = [1, input.Ids.Length];
        using var ids = OrtValue.CreateTensorValueFromMemory(input.Ids, shape);
        using var mask = OrtValue.CreateTensorValueFromMemory(input.Mask, shape);
        using var types = OrtValue.CreateTensorValueFromMemory(input.TokenTypes, shape);
        using var run = new RunOptions();
        using var output = _model.Run(run, ["input_ids", "attention_mask", "token_type_ids"],
            [ids, mask, types], _model.OutputNames);
        var logit = output[0].GetTensorDataAsSpan<float>()[0];
        if (!float.IsFinite(logit)) throw new InvalidDataException("First-contact model returned a nonfinite logit.");
        return Sigmoid(logit);
    }

    private static bool Contains(ReadOnlySpan<int> boundaries, int value)
    {
        var found = boundaries.BinarySearch(value);
        // Exact boundaries are inclusive starts and exclusive ends. Otherwise the predecessor determines membership.
        return ((found >= 0 ? found : ~found - 1) & 1) == 0;
    }

    // Generated half-open range boundaries from the unicode_categories 0.1.1 tables and private-use ranges
    // used by Hugging Face tokenizers v0.23.1. The older categorization intentionally differs from .NET Unicode.
    // Crate SHA-256 39ec24b3121d976906ece63c9daad25b85969647682eee313cb5779fdd69e14e.
    private static ReadOnlySpan<int> OldControl =>
    [
        0x0, 0x20, 0x7f, 0xa0, 0xad, 0xae, 0x600, 0x606, 0x61c, 0x61d, 0x6dd, 0x6de,
        0x70f, 0x710, 0x180e, 0x180f, 0x200b, 0x2010, 0x202a, 0x202f, 0x2060, 0x2065, 0x2066, 0x2070,
        0xe000, 0xf900, 0xfeff, 0xff00, 0xfff9, 0xfffc, 0x110bd, 0x110be, 0x1bca0, 0x1bca4, 0x1d173, 0x1d17b,
        0xe0001, 0xe0002, 0xe0020, 0xe0080, 0xf0000, 0xffffe, 0x100000, 0x10fffe,
    ];

    private static ReadOnlySpan<int> OldNonspacing =>
    [
        0x300, 0x370, 0x483, 0x488, 0x591, 0x5be, 0x5bf, 0x5c0, 0x5c1, 0x5c3, 0x5c4, 0x5c6,
        0x5c7, 0x5c8, 0x610, 0x61b, 0x64b, 0x660, 0x670, 0x671, 0x6d6, 0x6dd, 0x6df, 0x6e5,
        0x6e7, 0x6e9, 0x6ea, 0x6ee, 0x711, 0x712, 0x730, 0x74b, 0x7a6, 0x7b1, 0x7eb, 0x7f4,
        0x816, 0x81a, 0x81b, 0x824, 0x825, 0x828, 0x829, 0x82e, 0x859, 0x85c, 0x8e3, 0x903,
        0x93a, 0x93b, 0x93c, 0x93d, 0x941, 0x949, 0x94d, 0x94e, 0x951, 0x958, 0x962, 0x964,
        0x981, 0x982, 0x9bc, 0x9bd, 0x9c1, 0x9c5, 0x9cd, 0x9ce, 0x9e2, 0x9e4, 0xa01, 0xa03,
        0xa3c, 0xa3d, 0xa41, 0xa43, 0xa47, 0xa49, 0xa4b, 0xa4e, 0xa51, 0xa52, 0xa70, 0xa72,
        0xa75, 0xa76, 0xa81, 0xa83, 0xabc, 0xabd, 0xac1, 0xac6, 0xac7, 0xac9, 0xacd, 0xace,
        0xae2, 0xae4, 0xb01, 0xb02, 0xb3c, 0xb3d, 0xb3f, 0xb40, 0xb41, 0xb45, 0xb4d, 0xb4e,
        0xb56, 0xb57, 0xb62, 0xb64, 0xb82, 0xb83, 0xbc0, 0xbc1, 0xbcd, 0xbce, 0xc00, 0xc01,
        0xc3e, 0xc41, 0xc46, 0xc49, 0xc4a, 0xc4e, 0xc55, 0xc57, 0xc62, 0xc64, 0xc81, 0xc82,
        0xcbc, 0xcbd, 0xcbf, 0xcc0, 0xcc6, 0xcc7, 0xccc, 0xcce, 0xce2, 0xce4, 0xd01, 0xd02,
        0xd41, 0xd45, 0xd4d, 0xd4e, 0xd62, 0xd64, 0xdca, 0xdcb, 0xdd2, 0xdd5, 0xdd6, 0xdd7,
        0xe31, 0xe32, 0xe34, 0xe3b, 0xe47, 0xe4f, 0xeb1, 0xeb2, 0xeb4, 0xeba, 0xebb, 0xebd,
        0xec8, 0xece, 0xf18, 0xf1a, 0xf35, 0xf36, 0xf37, 0xf38, 0xf39, 0xf3a, 0xf71, 0xf7f,
        0xf80, 0xf85, 0xf86, 0xf88, 0xf8d, 0xf98, 0xf99, 0xfbd, 0xfc6, 0xfc7, 0x102d, 0x1031,
        0x1032, 0x1038, 0x1039, 0x103b, 0x103d, 0x103f, 0x1058, 0x105a, 0x105e, 0x1061, 0x1071, 0x1075,
        0x1082, 0x1083, 0x1085, 0x1087, 0x108d, 0x108e, 0x109d, 0x109e, 0x135d, 0x1360, 0x1712, 0x1715,
        0x1732, 0x1735, 0x1752, 0x1754, 0x1772, 0x1774, 0x17b4, 0x17b6, 0x17b7, 0x17be, 0x17c6, 0x17c7,
        0x17c9, 0x17d4, 0x17dd, 0x17de, 0x180b, 0x180e, 0x18a9, 0x18aa, 0x1920, 0x1923, 0x1927, 0x1929,
        0x1932, 0x1933, 0x1939, 0x193c, 0x1a17, 0x1a19, 0x1a1b, 0x1a1c, 0x1a56, 0x1a57, 0x1a58, 0x1a5f,
        0x1a60, 0x1a61, 0x1a62, 0x1a63, 0x1a65, 0x1a6d, 0x1a73, 0x1a7d, 0x1a7f, 0x1a80, 0x1ab0, 0x1abe,
        0x1b00, 0x1b04, 0x1b34, 0x1b35, 0x1b36, 0x1b3b, 0x1b3c, 0x1b3d, 0x1b42, 0x1b43, 0x1b6b, 0x1b74,
        0x1b80, 0x1b82, 0x1ba2, 0x1ba6, 0x1ba8, 0x1baa, 0x1bab, 0x1bae, 0x1be6, 0x1be7, 0x1be8, 0x1bea,
        0x1bed, 0x1bee, 0x1bef, 0x1bf2, 0x1c2c, 0x1c34, 0x1c36, 0x1c38, 0x1cd0, 0x1cd3, 0x1cd4, 0x1ce1,
        0x1ce2, 0x1ce9, 0x1ced, 0x1cee, 0x1cf4, 0x1cf5, 0x1cf8, 0x1cfa, 0x1dc0, 0x1df6, 0x1dfc, 0x1e00,
        0x20d0, 0x20dd, 0x20e1, 0x20e2, 0x20e5, 0x20f1, 0x2cef, 0x2cf2, 0x2d7f, 0x2d80, 0x2de0, 0x2e00,
        0x302a, 0x302e, 0x3099, 0x309b, 0xa66f, 0xa670, 0xa674, 0xa67e, 0xa69e, 0xa6a0, 0xa6f0, 0xa6f2,
        0xa802, 0xa803, 0xa806, 0xa807, 0xa80b, 0xa80c, 0xa825, 0xa827, 0xa8c4, 0xa8c5, 0xa8e0, 0xa8f2,
        0xa926, 0xa92e, 0xa947, 0xa952, 0xa980, 0xa983, 0xa9b3, 0xa9b4, 0xa9b6, 0xa9ba, 0xa9bc, 0xa9bd,
        0xa9e5, 0xa9e6, 0xaa29, 0xaa2f, 0xaa31, 0xaa33, 0xaa35, 0xaa37, 0xaa43, 0xaa44, 0xaa4c, 0xaa4d,
        0xaa7c, 0xaa7d, 0xaab0, 0xaab1, 0xaab2, 0xaab5, 0xaab7, 0xaab9, 0xaabe, 0xaac0, 0xaac1, 0xaac2,
        0xaaec, 0xaaee, 0xaaf6, 0xaaf7, 0xabe5, 0xabe6, 0xabe8, 0xabe9, 0xabed, 0xabee, 0xfb1e, 0xfb1f,
        0xfe00, 0xfe10, 0xfe20, 0xfe30, 0x101fd, 0x101fe, 0x102e0, 0x102e1, 0x10376, 0x1037b, 0x10a01, 0x10a04,
        0x10a05, 0x10a07, 0x10a0c, 0x10a10, 0x10a38, 0x10a3b, 0x10a3f, 0x10a40, 0x10ae5, 0x10ae7, 0x11001, 0x11002,
        0x11038, 0x11047, 0x1107f, 0x11082, 0x110b3, 0x110b7, 0x110b9, 0x110bb, 0x11100, 0x11103, 0x11127, 0x1112c,
        0x1112d, 0x11135, 0x11173, 0x11174, 0x11180, 0x11182, 0x111b6, 0x111bf, 0x111ca, 0x111cd, 0x1122f, 0x11232,
        0x11234, 0x11235, 0x11236, 0x11238, 0x112df, 0x112e0, 0x112e3, 0x112eb, 0x11300, 0x11302, 0x1133c, 0x1133d,
        0x11340, 0x11341, 0x11366, 0x1136d, 0x11370, 0x11375, 0x114b3, 0x114b9, 0x114ba, 0x114bb, 0x114bf, 0x114c1,
        0x114c2, 0x114c4, 0x115b2, 0x115b6, 0x115bc, 0x115be, 0x115bf, 0x115c1, 0x115dc, 0x115de, 0x11633, 0x1163b,
        0x1163d, 0x1163e, 0x1163f, 0x11641, 0x116ab, 0x116ac, 0x116ad, 0x116ae, 0x116b0, 0x116b6, 0x116b7, 0x116b8,
        0x1171d, 0x11720, 0x11722, 0x11726, 0x11727, 0x1172c, 0x16af0, 0x16af5, 0x16b30, 0x16b37, 0x16f8f, 0x16f93,
        0x1bc9d, 0x1bc9f, 0x1d167, 0x1d16a, 0x1d17b, 0x1d183, 0x1d185, 0x1d18c, 0x1d1aa, 0x1d1ae, 0x1d242, 0x1d245,
        0x1da00, 0x1da37, 0x1da3b, 0x1da6d, 0x1da75, 0x1da76, 0x1da84, 0x1da85, 0x1da9b, 0x1daa0, 0x1daa1, 0x1dab0,
        0x1e8d0, 0x1e8d7, 0xe0100, 0xe01f0,
    ];

    private static ReadOnlySpan<int> OldPunctuation =>
    [
        0x21, 0x24, 0x25, 0x2b, 0x2c, 0x30, 0x3a, 0x3c, 0x3f, 0x41, 0x5b, 0x5e,
        0x5f, 0x60, 0x7b, 0x7c, 0x7d, 0x7e, 0xa1, 0xa2, 0xa7, 0xa8, 0xab, 0xac,
        0xb6, 0xb8, 0xbb, 0xbc, 0xbf, 0xc0, 0x37e, 0x37f, 0x387, 0x388, 0x55a, 0x560,
        0x589, 0x58b, 0x5be, 0x5bf, 0x5c0, 0x5c1, 0x5c3, 0x5c4, 0x5c6, 0x5c7, 0x5f3, 0x5f5,
        0x609, 0x60b, 0x60c, 0x60e, 0x61b, 0x61c, 0x61e, 0x620, 0x66a, 0x66e, 0x6d4, 0x6d5,
        0x700, 0x70e, 0x7f7, 0x7fa, 0x830, 0x83f, 0x85e, 0x85f, 0x964, 0x966, 0x970, 0x971,
        0xaf0, 0xaf1, 0xdf4, 0xdf5, 0xe4f, 0xe50, 0xe5a, 0xe5c, 0xf04, 0xf13, 0xf14, 0xf15,
        0xf3a, 0xf3e, 0xf85, 0xf86, 0xfd0, 0xfd5, 0xfd9, 0xfdb, 0x104a, 0x1050, 0x10fb, 0x10fc,
        0x1360, 0x1369, 0x1400, 0x1401, 0x166d, 0x166f, 0x169b, 0x169d, 0x16eb, 0x16ee, 0x1735, 0x1737,
        0x17d4, 0x17d7, 0x17d8, 0x17db, 0x1800, 0x180b, 0x1944, 0x1946, 0x1a1e, 0x1a20, 0x1aa0, 0x1aa7,
        0x1aa8, 0x1aae, 0x1b5a, 0x1b61, 0x1bfc, 0x1c00, 0x1c3b, 0x1c40, 0x1c7e, 0x1c80, 0x1cc0, 0x1cc8,
        0x1cd3, 0x1cd4, 0x2010, 0x2028, 0x2030, 0x2044, 0x2045, 0x2052, 0x2053, 0x205f, 0x207d, 0x207f,
        0x208d, 0x208f, 0x2308, 0x230c, 0x2329, 0x232b, 0x2768, 0x2776, 0x27c5, 0x27c7, 0x27e6, 0x27f0,
        0x2983, 0x2999, 0x29d8, 0x29dc, 0x29fc, 0x29fe, 0x2cf9, 0x2cfd, 0x2cfe, 0x2d00, 0x2d70, 0x2d71,
        0x2e00, 0x2e2f, 0x2e30, 0x2e43, 0x3001, 0x3004, 0x3008, 0x3012, 0x3014, 0x3020, 0x3030, 0x3031,
        0x303d, 0x303e, 0x30a0, 0x30a1, 0x30fb, 0x30fc, 0xa4fe, 0xa500, 0xa60d, 0xa610, 0xa673, 0xa674,
        0xa67e, 0xa67f, 0xa6f2, 0xa6f8, 0xa874, 0xa878, 0xa8ce, 0xa8d0, 0xa8f8, 0xa8fb, 0xa8fc, 0xa8fd,
        0xa92e, 0xa930, 0xa95f, 0xa960, 0xa9c1, 0xa9ce, 0xa9de, 0xa9e0, 0xaa5c, 0xaa60, 0xaade, 0xaae0,
        0xaaf0, 0xaaf2, 0xabeb, 0xabec, 0xfd3e, 0xfd40, 0xfe10, 0xfe1a, 0xfe30, 0xfe53, 0xfe54, 0xfe62,
        0xfe63, 0xfe64, 0xfe68, 0xfe69, 0xfe6a, 0xfe6c, 0xff01, 0xff04, 0xff05, 0xff0b, 0xff0c, 0xff10,
        0xff1a, 0xff1c, 0xff1f, 0xff21, 0xff3b, 0xff3e, 0xff3f, 0xff40, 0xff5b, 0xff5c, 0xff5d, 0xff5e,
        0xff5f, 0xff66, 0x10100, 0x10103, 0x1039f, 0x103a0, 0x103d0, 0x103d1, 0x1056f, 0x10570, 0x10857, 0x10858,
        0x1091f, 0x10920, 0x1093f, 0x10940, 0x10a50, 0x10a59, 0x10a7f, 0x10a80, 0x10af0, 0x10af7, 0x10b39, 0x10b40,
        0x10b99, 0x10b9d, 0x11047, 0x1104e, 0x110bb, 0x110bd, 0x110be, 0x110c2, 0x11140, 0x11144, 0x11174, 0x11176,
        0x111c5, 0x111ca, 0x111cd, 0x111ce, 0x111db, 0x111dc, 0x111dd, 0x111e0, 0x11238, 0x1123e, 0x112a9, 0x112aa,
        0x114c6, 0x114c7, 0x115c1, 0x115d8, 0x11641, 0x11644, 0x1173c, 0x1173f, 0x12470, 0x12475, 0x16a6e, 0x16a70,
        0x16af5, 0x16af6, 0x16b37, 0x16b3c, 0x16b44, 0x16b45, 0x1bc9f, 0x1bca0, 0x1da87, 0x1da8c,
    ];

    // The evaluated cutoff is in logits. Apply the same monotonic mapping to it and to every score for durable storage.
    private static double Sigmoid(double value) => value >= 0 ? 1 / (1 + Math.Exp(-value)) : Math.Exp(value) / (1 + Math.Exp(value));

    public void Dispose() => _model.Dispose();
}
