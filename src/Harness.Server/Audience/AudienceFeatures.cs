/// <summary>
/// The cached-cards model's inputs, addressee-tt-0.6 under guide 0.3 (rc2.1's <c>features.py</c> and <c>render.card_text</c>),
/// ported exactly: the text of a card without facts (encoded once and cached), the line with the line before it, and
/// the per-person (26) and per-line (18) vectors built from the conversation and the rules (<see cref="AudienceRules"/>).
/// </summary>
internal static class AudienceFeatures
{
    internal const string RenderVersion = "addressee-tt-0.6";
    internal const int PersonDimensions = 26;
    internal const int LineDimensions = 18;
    private const int MaxCardCharacters = 240;

    /// <summary>The cached part of a card: its label, aliases and features, cut to 240 code points from the end.</summary>
    internal static string CardText(AudienceCard card)
    {
        var head = card.Label + (card.Aliases.Count > 0 ? $" ({string.Join(", ", card.Aliases)})" : "");
        var budget = MaxCardCharacters - PythonText.CodePointLength(head);
        var features = new List<string>();
        var used = 0;
        foreach (var feature in card.Features)
        {
            var piece = $"{feature.Key}: {feature.Value}";
            var length = PythonText.CodePointLength(piece);
            if (used + length + 2 > budget) break;
            features.Add(piece);
            used += length + 2;
        }
        return head + (features.Count > 0 ? ". " + string.Join("; ", features) : "");
    }

    /// <summary>
    /// The text the line encoder reads and the length of the current line within it, in UTF-16 units (the reference
    /// counts code points; tokens are compared against it by their UTF-16 offsets, the same boundary).
    /// </summary>
    internal static (string Text, int CurrentLength) LineInput(AudienceRequest request)
    {
        var current = $"\"{request.Text}\"";
        return request.History.Count > 0
            ? (current + $" Before: \"{request.History[^1].Text}\"", current.Length)
            : (current, current.Length);
    }

    /// <summary>The per-person and per-line vectors, built from one reading of the rules.</summary>
    internal static (float[,] Person, float[] Line) Build(AudienceRequest request)
    {
        var (match, line) = AudienceRules.MatchSignals(request);
        var rules = AudienceRules.Answer(request);
        return (Person(request, match, rules.Probabilities), Line(request, line, rules));
    }

    private static float[,] Person(AudienceRequest request, IReadOnlyList<double[]> match, IReadOnlyList<double> rules)
    {
        var history = request.History;
        var last = history.Count > 0 ? history[^1] : null;
        var myLast = history.LastOrDefault(line => line.Speaker == AudienceRequest.Player);
        var count = request.Present.Count;
        var answering = AudienceRules.Answered(request);
        var result = new float[count, PersonDimensions];
        for (var index = 0; index < count; index++)
        {
            var id = request.Present[index].Id;
            var theirs = last is not null && last.Speaker == id && (last.To.Contains(AudienceRequest.Player) || last.To.Count == 0);
            double[] values =
            [
                // Distance near, mid, far, unknown; in view yes, no, unknown; in group yes, no, unknown; following, asked
                // you, spoke with you last: no spatial facts, so every one is unknown or false.
                0, 0, 0, 1, 0, 0, 1, 0, 0, 1, 0, 0, 0,
                theirs ? 1 : 0,
                theirs && PythonText.RightStrip(last!.Text).TrimEnd('"', '\'').EndsWith('?') ? 1 : 0,
                myLast is not null && myLast.To.Count == 1 && myLast.To[0] == id ? 1 : 0,
                history.Any(line => line.Speaker == id) ? 1 : 0,
                history.Any(line => line.Speaker == AudienceRequest.Player && line.To.Contains(id)) ? 1 : 0,
                1.0 / count,
                .. match[index],
                rules[index],
                answering == id ? 1 : 0,
            ];
            for (var column = 0; column < PersonDimensions; column++) result[index, column] = (float)values[column];
        }
        return result;
    }

    private static float[] Line(AudienceRequest request, double[] line, AudienceAnswer rules)
    {
        var count = Math.Min(request.Present.Count, AudienceRequest.MaxPresent);
        var values = new float[LineDimensions];
        values[count - 1] = 1;
        // values[8]: any spatial fact (never); values[16]: a character speaking (never).
        values[9] = request.History.Count > 0 ? 1 : 0;
        values[10] = (float)line[0];
        values[11] = (float)line[1];
        values[12] = (float)rules.Unclear;
        values[13] = (float)rules.ToGroup;
        values[14] = (float)line[2];
        values[15] = (float)line[3];
        values[17] = AudienceRules.RoomWords(request.Text) ? 1 : 0;
        return values;
    }
}
