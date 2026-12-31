using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

// How an MCP request for input is presented in a text channel, and which replies answer it.
public sealed class ChannelMcpElicitationTests
{
    private static McpElicitationField Enum(params string[] titles) => new("target", "enum", "Target", "Where to deploy", true,
        null, null, null, null, null, titles.Select((title, index) => new McpElicitationOption($"value-{index}", title)).ToArray(),
        null, null, null);

    private static McpElicitationField Field(string name, string type) =>
        new(name, type, null, null, false, null, null, null, null, null, null, null, null, null);

    private static McpElicitationService.Created Request(string mode, string message, IReadOnlyList<McpElicitationField>? fields,
        string? url = null) =>
        new(Guid.NewGuid(), new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "deploy", "deploy__ship"),
            mode, message, fields, url, new DateTimeOffset(2026, 10, 27, 14, 32, 0, TimeSpan.Zero));

    [Fact]
    public void OnlyOneEnumOrBooleanFieldWithDistinctChoicesIsASimpleQuestion()
    {
        var question = Assert.IsType<ChannelMcpElicitations.Question>(ChannelMcpElicitations.SimpleQuestion("form", [Enum("Staging", "Production")]));
        Assert.Equal(["Staging", "Production", "Decline request", "Cancel request"], question.Choices.Select(choice => choice.Label));
        Assert.Equal(["accept", "accept", "decline", "cancel"], question.Choices.Select(choice => choice.Action));
        Assert.Equal("value-1", question.Choices[1].Value!.Value.GetString());
        Assert.Null(question.Choices[2].Value);

        var boolean = Assert.IsType<ChannelMcpElicitations.Question>(ChannelMcpElicitations.SimpleQuestion("form", [Field("confirm", "boolean")]));
        Assert.Equal(["Yes", "No", "Decline request", "Cancel request"], boolean.Choices.Select(choice => choice.Label));
        Assert.Equal([JsonValueKind.True, JsonValueKind.False], boolean.Choices.Take(2).Select(choice => choice.Value!.Value.ValueKind));

        // Two choices of the twelve a question holds are Decline and Cancel.
        Assert.NotNull(ChannelMcpElicitations.SimpleQuestion("form", [Enum([.. Enumerable.Range(1, 10).Select(index => $"Region {index}")])]));
        Assert.Null(ChannelMcpElicitations.SimpleQuestion("form", [Enum([.. Enumerable.Range(1, 11).Select(index => $"Region {index}")])]));
        Assert.Null(ChannelMcpElicitations.SimpleQuestion("form", [Enum("Only")]));
        // Choices that cannot be told apart by their label (typed or as Cloak's selection content).
        Assert.Null(ChannelMcpElicitations.SimpleQuestion("form", [Enum("Staging", "staging")]));
        Assert.Null(ChannelMcpElicitations.SimpleQuestion("form", [Enum("Staging", "Cancel request")]));
        Assert.Null(ChannelMcpElicitations.SimpleQuestion("form", [Enum("Staging", "decline")]));
        // Every other request is answered in the web UI.
        Assert.Null(ChannelMcpElicitations.SimpleQuestion("form", [Field("name", "string")]));
        Assert.Null(ChannelMcpElicitations.SimpleQuestion("form", [Field("count", "integer")]));
        Assert.Null(ChannelMcpElicitations.SimpleQuestion("form", [Field("confirm", "boolean"), Field("note", "string")]));
        Assert.Null(ChannelMcpElicitations.SimpleQuestion("url", null));

        // Long titles are cut to Cloak's select label, which is then the exact answer content.
        var long_ = ChannelMcpElicitations.SimpleQuestion("form", [Enum(new string('a', 150), "Line\nbreak")])!;
        Assert.Equal(ChannelMcpElicitations.MaxChoiceLabelCharacters, long_.Choices[0].Label.Length);
        Assert.Equal("Line break", long_.Choices[1].Label);
    }

    [Fact]
    public void TypedRepliesNameANumberOrLabelAndControlsALabelOrId()
    {
        var question = ChannelMcpElicitations.SimpleQuestion("form", [Enum("2", "1")])!;
        // A typed number is the position in the numbered list. When it is the label of another choice too, it names neither.
        Assert.Null(ChannelMcpElicitations.Match(question, " 2 ", selected: false));
        var ordered = ChannelMcpElicitations.SimpleQuestion("form", [Enum("1", "2", "50")])!;
        Assert.Equal("option-2", ChannelMcpElicitations.Match(ordered, " 2 ", selected: false)!.Id);
        Assert.Equal("option-3", ChannelMcpElicitations.Match(ordered, "50", selected: false)!.Id);
        Assert.Equal("cancel", ChannelMcpElicitations.Match(question, "4", selected: false)!.Id);
        Assert.Null(ChannelMcpElicitations.Match(question, "5", selected: false));
        Assert.Null(ChannelMcpElicitations.Match(question, "0", selected: false));
        Assert.Equal("decline", ChannelMcpElicitations.Match(question, "decline REQUEST", selected: false)!.Id);
        Assert.Null(ChannelMcpElicitations.Match(question, "decline", selected: false));
        Assert.Null(ChannelMcpElicitations.Match(question, "  ", selected: false));
        // A selected control carries its label, or its id when Cloak could not recover the card.
        Assert.Equal("option-1", ChannelMcpElicitations.Match(question, "2", selected: true)!.Id);
        Assert.Equal("option-1", ChannelMcpElicitations.Match(question, "option-1", selected: true)!.Id);
        Assert.Null(ChannelMcpElicitations.Match(question, "option-1", selected: false));
    }

    [Fact]
    public void ASimpleRequestIsAQuestionNamingTheServerWithinTheCardBounds()
    {
        var request = Request("form", "Where should it go? " + new string('x', 5_000), [Enum("Staging", "Production")]);
        var projection = ChannelMcpElicitations.Present(request);
        var presentation = ChannelPresentationContract.Validate(projection.Presentation!);
        Assert.Equal(ChannelPresentationKind.Question, presentation.Kind);
        Assert.Equal("Request from MCP server 'deploy'", presentation.Title);
        var question = presentation.Question!;
        Assert.Equal(request.Id.ToString("D"), question.Id);
        Assert.StartsWith("MCP server 'deploy' asks: Where should it go? xxx", question.Prompt, StringComparison.Ordinal);
        Assert.EndsWith("…\n\nTarget: Where to deploy", question.Prompt, StringComparison.Ordinal);
        Assert.False(question.AllowMultiple || question.AllowCustomResponse);
        Assert.Equal(["option-1", "option-2", "decline", "cancel"], question.Choices.Select(choice => choice.Id));
        Assert.True(ChannelPresentationContract.QuestionFallback(question, channelMessage: true).Length <= ChannelMcpElicitations.MaxQuestionTextCharacters);
        Assert.StartsWith(ChannelPresentationContract.QuestionFallback(question, channelMessage: true), projection.Content, StringComparison.Ordinal);
        Assert.Contains("If it is not answered by 14:32 UTC, it is declined.", projection.Content, StringComparison.Ordinal);
        Assert.Equal("Declined if not answered by 14:32 UTC", presentation.Footer);
    }

    [Fact]
    public void OtherRequestsAreANoticeToAnswerInTheWebUiAndNeverCarryTheLink()
    {
        var form = ChannelMcpElicitations.Present(Request("form", "Tell me about you",
            [Field("name", "string"), Field("age", "integer") with { Title = "Age" }]));
        var notice = ChannelPresentationContract.Validate(form.Presentation!);
        Assert.Equal((ChannelPresentationKind.Notice, null), (notice.Kind, notice.Question));
        Assert.Equal("MCP server 'deploy' needs an answer in the Harness web UI", notice.Summary);
        Assert.Contains("MCP server 'deploy' asks: Tell me about you", form.Content, StringComparison.Ordinal);
        Assert.Contains("2 fields (name, Age)", form.Content, StringComparison.Ordinal);
        Assert.Contains("Open this conversation in the Harness web UI to answer it. If it is not answered by 14:32 UTC, it is declined.",
            form.Content, StringComparison.Ordinal);

        const string url = "https://auth.example.com/consent?state=SECRET-STATE";
        var link = ChannelMcpElicitations.Present(Request("url",
            $"Open {url} or auth.example.com/consent?state=SECRET-STATE (also http://other.example/x) to continue", null, url));
        var serialized = ChannelOutboxStore.SerializePresentation(link.Presentation!);
        foreach (var text in new[] { link.Content, serialized })
        {
            Assert.DoesNotContain("auth.example.com", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("SECRET-STATE", text, StringComparison.Ordinal);
            Assert.DoesNotContain("://", text, StringComparison.Ordinal);
        }
        Assert.Contains("The link is shown only in the Harness web UI", link.Content, StringComparison.Ordinal);
        Assert.Contains($"Open {ChannelMcpElicitations.WebLink} or {ChannelMcpElicitations.WebLink}", link.Content, StringComparison.Ordinal);
    }

    [Fact]
    public void ARetiredQuestionCardNamesItsOutcomeAndWhyWhenItWasNotTheOwner()
    {
        Assert.Equal("Request answered", ChannelMcpElicitationCardWorker.Outcome("accepted", "Answered by the owner."));
        Assert.Equal("Request declined", ChannelMcpElicitationCardWorker.Outcome("declined", "Answered by the owner."));
        // A device confirmation's control reads Deny.
        Assert.Equal("Denied", ChannelMcpElicitationCardWorker.Outcome("declined", "Answered by the owner.", deviceConfirmation: true));
        Assert.Equal("Approved once", ChannelMcpElicitationCardWorker.Outcome("approved_once", null, deviceConfirmation: true));
        Assert.Equal("Request cancelled: The tool call ended before an answer.",
            ChannelMcpElicitationCardWorker.Outcome("cancelled", "The tool call ended before an answer."));
        Assert.Equal("Request expired: Not answered within 10 minutes.", ChannelMcpElicitationCardWorker.Outcome("expired", "Not answered within 10 minutes."));
        // Pending past its expiry (nobody closed it), or a request whose row is gone.
        Assert.Equal("Request expired", ChannelMcpElicitationCardWorker.Outcome("pending", null));
        Assert.Equal("Request closed", ChannelMcpElicitationCardWorker.Outcome("closed", null));
        Assert.Equal("Declined: Not answered within 5 minutes.",
            ChannelMcpElicitationCardWorker.Outcome("expired", "Not answered within 5 minutes.", deviceConfirmation: true));
        Assert.Equal("Declined", ChannelMcpElicitationCardWorker.Outcome("pending", null, deviceConfirmation: true));
        Assert.True(ChannelMcpElicitationCardWorker.Outcome("cancelled", new string('x', 500)).Length <= 220);
    }
}
