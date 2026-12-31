using System.Text.Json;

/// <summary>
/// How the model itself starts a long call in the background (docs/execution.md#starting-a-call-in-the-background). The same two
/// options, with the same meaning, are on every tool that Harness runs and that can take long. <c>background</c> starts the call as
/// a job whose result arrives by itself. <c>yield</c> also ends the turn, once the other calls of the same response have run, and
/// the result wakes the conversation.
/// </summary>
internal readonly record struct BackgroundStart(bool Requested, bool Yields)
{
    internal const string Background = "background";
    internal const string Yield = "yield";
    internal static readonly string[] Properties = [Background, Yield];

    internal static readonly object BackgroundSchema = new
    {
        type = "boolean",
        @default = false,
        description = "Start it and go on with other work; the result arrives by itself."
    };
    internal static readonly object YieldSchema = new
    {
        type = "boolean",
        @default = false,
        description = "With background, when only this result is left to wait for: end your turn now; the result wakes you."
    };

    /// <summary>What the model reads with the receipt of a call that ends its turn.</summary>
    internal const string TurnEnds = "Your turn ends now. The result wakes this conversation.";
    internal const string YieldNeedsBackground = "'yield' works only with 'background' true.";

    /// <summary>yield alone means both; only an explicit background false contradicts it.</summary>
    internal static bool TryRead(JsonElement root, string tool, out BackgroundStart start, out string? error)
    {
        start = default;
        var background = Read(Background, out error);
        if (error is not null) return false;
        var yields = Read(Yield, out error) == true;
        if (error is not null) return false;
        if (yields && background == false)
        {
            error = $"{tool}: {YieldNeedsBackground}";
            return false;
        }
        start = new(background == true || yields, yields);
        return true;

        bool? Read(string name, out string? failure)
        {
            failure = null;
            if (!root.TryGetProperty(name, out var value)) return null;
            if (value.ValueKind is JsonValueKind.True or JsonValueKind.False) return value.GetBoolean();
            failure = $"{tool} argument '{name}' must be true or false.";
            return null;
        }
    }

    /// <summary>
    /// The reply people read in the web app, a channel or a voice call when a turn ended to wait for these calls. It names their
    /// kind only: a channel is not where a command's text belongs, and the page shows the call itself.
    /// </summary>
    internal static string AssistantContent(IReadOnlyCollection<string> tools)
    {
        var waits = tools.Select(Kind).GroupBy(kind => kind).Select(same => same.Count() == 1
            ? $"{same.Key.One} {same.Key.Ends}" : $"one of {same.Count()} {same.Key.Many} {same.Key.Ends}");
        return $"Paused until {string.Join(" or ", waits)}. Harness will wake this conversation then.";
    }

    private static (string One, string Many, string Ends) Kind(string tool) => tool switch
    {
        _ when ImageTools.Names.Contains(tool) => ("a picture", "pictures", "is ready"),
        VideoGenerateTool.Name => ("a video", "videos", "is ready"),
        SshTool.Name => ("a command on SSH hosts", "commands on SSH hosts", "ends"),
        _ => ("a command", "commands", "ends")
    };
}
