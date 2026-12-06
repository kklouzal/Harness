using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

public sealed class EttinTokenizerTests
{
    [Fact]
    public void PrefixMatchesFullEncodingAcrossTruncationAndLargeMergeRuns()
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, TokenizerArtifact());
            var tokenizer = EttinTokenizer.Load(path);
            string[] texts =
            [
                "",
                "[CLS] bbaaa\r\n [SEP]",
                "  [X] [XY] e\u0301x éx é é \u2028 한글 𐐀 🙂",
                "leading \udfff ends",
                new string('b', 127),
                new string('b', 128),
                new string('b', 129),
                string.Concat(Enumerable.Repeat("bbabba", 140)),
                string.Concat(Enumerable.Repeat("bbae\u0301x   [XY] 😀٬", 140)),
                string.Concat(Enumerable.Repeat("caféＸ𐐀汉", 77)),
            ];
            foreach (var text in texts)
            {
                var full = tokenizer.EncodeWithOffsets(text, int.MaxValue).Ids;
                foreach (var limit in new[] { 1, 2, 96, 321, full.Length, full.Length + 1 })
                    Assert.Equal(full.Take(limit), tokenizer.EncodePrefix(text, limit));
            }
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static string TokenizerArtifact()
    {
        // Repeated b pairs create rank ties. Subsequent merges change both neighbors and invalidate queued pairs.
        string[][] merges = [["b", "ba"], ["b", "b"], ["bb", "bb"], ["a", "b"], ["ab", "ab"], ["b", "a"], ["ba", "ba"]];
        var vocabulary = new Dictionary<string, int>();
        var escaped = 256;
        for (var value = 0; value < 256; value++)
        {
            var printable = value is >= '!' and <= '~' or >= 0xA1 and <= 0xAC or >= 0xAE and <= 0xFF;
            vocabulary.Add(((char)(printable ? value : escaped++)).ToString(), value);
        }
        foreach (var pair in merges)
            vocabulary.Add(string.Concat(pair), vocabulary.Count);
        var added = new[]
        {
            AddedToken("[CLS]", 400, normalized: false),
            AddedToken("[SEP]", 401, normalized: false),
            AddedToken("[X]", 402, normalized: false, lstrip: true),
            AddedToken("[XY]", 403, normalized: false, lstrip: true),
            AddedToken("é", 404, normalized: true),
            AddedToken("éx", 405, normalized: true),
        };
        return JsonSerializer.Serialize(new
        {
            normalizer = new { type = "NFC" },
            pre_tokenizer = new { type = "ByteLevel", add_prefix_space = false, use_regex = true },
            model = new { type = "BPE", dropout = (double?)null, byte_fallback = false, vocab = vocabulary, merges },
            added_tokens = added,
            post_processor = new
            {
                type = "TemplateProcessing",
                special_tokens = new Dictionary<string, object>
                {
                    ["[CLS]"] = new { ids = new[] { 400 } },
                    ["[SEP]"] = new { ids = new[] { 401 } },
                },
            },
        });

        static object AddedToken(string content, int id, bool normalized, bool lstrip = false) =>
            new { content, id, normalized, lstrip, single_word = false, rstrip = false };
    }
}
