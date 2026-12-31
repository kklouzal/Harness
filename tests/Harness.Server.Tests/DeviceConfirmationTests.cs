using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Harness.Server.Tests;

// Device protections without a database: which folders an owner may approve, what a card offers, how a channel presents and
// matches it, and what the model is told (docs/design/device-protections.md).
public sealed class DeviceConfirmationTests
{
    [Theory]
    [InlineData("linux", "/srv/data", "/srv/data")]
    [InlineData("linux", "/srv/data/", "/srv/data")]
    [InlineData("macos", "/Users/me/Projects", "/Users/me/Projects")]
    [InlineData("windows", @"D:\Projects\", @"D:\Projects")]
    [InlineData("windows", "D:/Projects/app", @"D:\Projects\app")]
    [InlineData("windows", @"\\server\share\folder", @"\\server\share\folder")]
    [InlineData("windows", @"C:\Users\me\Harness", @"C:\Users\me\Harness")]
    public void AnAbsoluteFolderBelowARootIsAcceptedInItsDevicesForm(string os, string path, string stored) =>
        Assert.Equal(stored, DeviceApprovedFolders.Normalize(os, os == "windows" ? @"C:\Users\me" : "/home/me", path, out _));

    [Theory]
    [InlineData("linux", "/")]
    [InlineData("linux", "//")]
    [InlineData("linux", "srv/data")]
    [InlineData("linux", "~/Projects")]
    [InlineData("linux", "/home/me")]
    [InlineData("linux", "/home/me/")]
    [InlineData("linux", "/srv/../etc")]
    [InlineData("linux", "/srv/./data")]
    [InlineData("linux", "/srv//data")]
    [InlineData("linux", "/srv/da\nta")]
    [InlineData("linux", "")]
    [InlineData("windows", @"C:\")]
    [InlineData("windows", "C:")]
    [InlineData("windows", @"c:\users\ME")]
    [InlineData("windows", @"\\server\share")]
    [InlineData("windows", @"\\server\share\")]
    [InlineData("windows", @"Projects\app")]
    [InlineData("windows", @"D:\a\..\b")]
    [InlineData("linux", "/home")]
    [InlineData("linux", "/etc/nginx")]
    [InlineData("linux", "/usr/local/share")]
    [InlineData("linux", "/boot")]
    [InlineData("linux", "/home/me/.ssh")]
    [InlineData("macos", "/System/Library")]
    [InlineData("windows", @"C:\Users")]
    [InlineData("windows", @"C:\Windows\Temp")]
    [InlineData("windows", @"C:\Program Files (x86)\App")]
    [InlineData("windows", @"C:\ProgramData\App")]
    public void ARootTheHomeASystemOrProtectedFolderOrAnUnclearPathIsRefused(string os, string path)
    {
        Assert.Null(DeviceApprovedFolders.Normalize(os, os == "windows" ? @"C:\Users\me" : "/home/me", path, out var error));
        Assert.False(string.IsNullOrEmpty(error));
    }

    [Fact]
    public void AnOverlongFolderIsRefused() =>
        Assert.Null(DeviceApprovedFolders.Normalize("linux", "/home/me", "/" + new string('a', DeviceApprovedFolders.MaxPathLength), out _));

    private static readonly DeviceConfirmationFinding Outside = new("delete_outside_folders", "rm deletes /srv/data/old.log.", ["/srv/data/old.log"],
        ["/srv", "/srv/data"]);

    [Theory]
    [InlineData(null, 300)]
    [InlineData("30", 30)]
    [InlineData("900", 900)]
    public void AnUnansweredConfirmationDeclinesAfterFiveMinutesUnlessConfigured(string? configured, int seconds) =>
        Assert.Equal(TimeSpan.FromSeconds(seconds), Service(configured).Timeout);

    [Theory]
    [InlineData("29")]
    [InlineData("901")]
    public void AConfirmationTimeoutOutsideItsBoundsIsRefused(string configured) =>
        Assert.Contains("from 30 to 900 seconds", Assert.Throws<InvalidOperationException>(() => Service(configured)).Message);

    private static DeviceConfirmationService Service(string? configured) => new(
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Postgres"] = "Host=unused",
            [DeviceConfirmationService.TimeoutSetting] = configured
        }).Build(), new AssistantDeltaBroadcaster(), [], NullLogger<DeviceConfirmationService>.Instance);

    [Fact]
    public void ACardOffersEachScopeOnlyWhereItCanBeGranted()
    {
        Assert.Equal("True: /srv, /srv/data", Text(DeviceConfirmationFinding.Scopes([Outside], false)));
        // A delete with nothing to grant (its target unresolved) can be approved once, or add another finding's folder.
        var unresolved = Outside with { Targets = ["$TARGET"], FolderChoices = [] };
        Assert.Equal("False: /srv, /srv/data", Text(DeviceConfirmationFinding.Scopes([Outside, unresolved], false)));
        Assert.Equal("False: ", Text(DeviceConfirmationFinding.Scopes([Outside], true)));
        Assert.Equal(["/srv/data"], DeviceConfirmationFinding.ConversationGrant([Outside, Outside with { Targets = ["/srv/data/b"] }]));

        static string Text((bool Conversation, IReadOnlyList<string> Folders) scopes) => $"{scopes.Conversation}: {string.Join(", ", scopes.Folders)}";
    }

    [Fact]
    public void WhatACardStoresIsBoundedAndAProtectedPathOffersNoFolder()
    {
        // A choice too long to store is left out; the deepest is always kept, since a conversation grant takes it.
        var many = Enumerable.Range(0, 20).Select(index => new DeviceActionFinding(DeviceActionKind.DeleteOutsideFolders, new string('r', 900),
            [.. Enumerable.Range(0, 9).Select(target => "/srv/" + new string('t', 700))],
            ["/" + new string('x', DeviceApprovedFolders.MaxPathLength), .. Enumerable.Range(0, 12).Select(choice => "/srv/c" + choice)])).ToArray();
        var stored = DeviceConfirmationFinding.From(new(many[..DeviceConfirmationFinding.MaxFindings]));
        Assert.Equal(DeviceConfirmationFinding.MaxFindings, stored.Count);
        Assert.All(stored, finding =>
        {
            Assert.True(finding.Reason.Length <= DeviceConfirmationFinding.MaxReasonLength);
            Assert.Equal(DeviceConfirmationFinding.MaxTargets, finding.Targets.Count);
            Assert.All(finding.Targets, target => Assert.True(target.Length <= DeviceConfirmationFinding.MaxTargetLength));
            Assert.Equal(DeviceConfirmationFinding.MaxChoices, finding.FolderChoices.Count);
            Assert.Equal("/srv/c11", finding.FolderChoices[^1]);
        });
        Assert.True(System.Text.Json.JsonSerializer.Serialize(stored).Length < 65_536);
        var written = DeviceConfirmationFinding.From(new([new(DeviceActionKind.ProtectedPath, "Writes ~/.bashrc.", ["/home/me/.bashrc"], ["/home/me"])]));
        Assert.Equal(("protected_path", 0), (written[0].Kind, written[0].FolderChoices.Count));
    }

    // D13 review: a terminal line is read as the terminal's line editor builds it.
    [Fact]
    public void TerminalInputIsSplitAndEditedAsTheLineEditorDoes()
    {
        static IReadOnlyList<string> Lines(string input, NodeRunSession.TerminalPending? pending = null) =>
            [.. NodeRunSession.SubmitTerminalInput(pending ?? NodeRunSession.TerminalPending.Empty, input).Lines.Select(line => line.Text)];
        Assert.Equal(["ls", "rm -rf ~/Documents"], Lines("ls\r\nrm -rf ~/Documents\n"));
        // Backspace and Delete erase; Ctrl+U erases the line and Ctrl+W a word.
        Assert.Equal(["rm -rf ~/Documents"], Lines("rm -rf ~/Harness/x" + new string('\u007f', 9) + "Documents\n"));
        Assert.Equal(["rm -rf ~/Documents"], Lines("rm -rf ~/Harness/xx\b\b\b\b\b\b\b\b\b\bDocuments\r"));
        Assert.Equal(["rm -rf ~/Documents"], Lines("ls ~/Harness\u0015rm -rf ~/Documents\n"));
        Assert.Equal(["rm -rf ~/Documents"], Lines("rm -rf ~/Harness/x \u0017~/Documents\n"));
        // Ctrl+C ends a line and Ctrl+O submits one; other control keys stay for the policy, which cannot read them.
        Assert.Equal(["ls ~/Harness/", "rm -rf ~/Documents"], Lines("ls ~/Harness/\u0003rm -rf ~/Documents\n"));
        Assert.Equal(["rm -rf ~/Documents"], Lines("rm -rf ~/Documents\u000f"));
        Assert.Equal(["\u001b[A"], Lines("\u001b[A\n"));
        // Text without a newline waits, edited, for the next call.
        var first = NodeRunSession.SubmitTerminalInput(NodeRunSession.TerminalPending.Empty, "rm -rf ~/Harness/x\u007f");
        Assert.Empty(first.Lines);
        Assert.Equal(["rm -rf ~/Harness/Documents"], Lines("Documents\n", first.Pending));
    }

    [Fact]
    public void AnOverlongTerminalLineKeepsItsStartAndCannotBeRead()
    {
        var submitted = NodeRunSession.SubmitTerminalInput(NodeRunSession.TerminalPending.Empty,
            "rm -rf ~/Documents" + new string(' ', NodeRunSession.MaxPendingTerminalLine));
        Assert.Empty(submitted.Lines);
        Assert.True(submitted.Pending.Overflow);
        Assert.StartsWith("rm -rf ~/Documents", submitted.Pending.Text);
        // Its newline submits it as overflowing, even when only blanks were cut off.
        var line = Assert.Single(NodeRunSession.SubmitTerminalInput(submitted.Pending, "\n").Lines);
        Assert.True(line.Overflow);
        Assert.True(DeviceActionPolicy.TooLongTerminalLine is { RequiresConfirmation: true, OnceOnly: true });
    }

    // A Bash or zsh line that history expansion replaces with text from the shell's history cannot be read before it runs;
    // text Bash leaves alone runs as the policy reads it.
    [Theory]
    [InlineData("!!", true)]
    [InlineData("sudo !!", true)]
    [InlineData("!rm", true)]
    [InlineData("!-2", true)]
    [InlineData("!?Documents?", true)]
    [InlineData("echo !$", true)]
    [InlineData("echo \"!!\"", true)]
    [InlineData("^Harness^Documents", true)]
    [InlineData("echo hi!", false)]
    [InlineData("[ ! -f x ] && touch x", false)]
    [InlineData("test \"$a\" != b", false)]
    [InlineData("kill $!", false)]
    [InlineData("echo ${!prefix*}", false)]
    [InlineData("ls [!a]*", false)]
    [InlineData("echo 'hi!!'", false)]
    [InlineData(@"echo \!\!", false)]
    [InlineData("git commit -m \"fix!\"", false)]
    public void HistoryExpansionMakesABashTerminalLineUnreadable(string text, bool history)
    {
        var line = new NodeRunSession.TerminalLine(text, false);
        Assert.Equal(history, NodeRunSession.UnreadableTerminalLine(["bash"], line) == DeviceActionPolicy.HistoryTerminalLine);
        Assert.Equal(history, NodeRunSession.UnreadableTerminalLine(["cmd", "zsh"], line) == DeviceActionPolicy.HistoryTerminalLine);
        // PowerShell and cmd expand no history.
        Assert.Null(NodeRunSession.UnreadableTerminalLine(["pwsh", "cmd"], line));
        Assert.True(DeviceActionPolicy.HistoryTerminalLine is { RequiresConfirmation: true, OnceOnly: true });
        Assert.Same(DeviceActionPolicy.TooLongTerminalLine, NodeRunSession.UnreadableTerminalLine(["bash"], line with { Overflow = true }));
    }

    [Fact]
    public void ALineThatStartsAnotherShellMakesLaterLinesThatShells()
    {
        Assert.Equal(["cmd", "powershell"], NodeRunSession.TerminalShells(["cmd"], "powershell -NoLogo"));
        Assert.Equal(["pwsh", "cmd"], NodeRunSession.TerminalShells(["pwsh"], "& 'C:\\Windows\\System32\\cmd.exe' /k"));
        Assert.Equal(["cmd", "bash"], NodeRunSession.TerminalShells(["cmd"], "wsl"));
        Assert.Equal(["bash", "fish"], NodeRunSession.TerminalShells(["bash"], "fish"));
        Assert.Equal(["bash"], NodeRunSession.TerminalShells(["bash"], "bash -l"));
        Assert.Equal(["bash"], NodeRunSession.TerminalShells(["bash"], "python3"));
        // Read with every shell the terminal may be running, a PowerShell delete in a cmd terminal asks.
        var decision = DeviceActionDecision.Combine([.. new[] { "cmd", "powershell" }.Select(shell => DeviceActionPolicy.Classify(new("exec_interactive",
            "windows", shell, @"Remove-Item C:\Users\ann\Documents -Recurse", null, [], @"C:\Users\ann",
            DeviceActionPolicy.DefaultApprovedFolders("windows", @"C:\Users\ann")), BashParserTests.Native))]);
        Assert.Equal(DeviceActionKind.DeleteOutsideFolders, Assert.Single(decision.Findings).Kind);
    }

    [Fact]
    public void AnAliasATerminalDefinesIsReadWithItsTextWhereALaterLineUsesIt()
    {
        static DeviceActionRequest Request(string os, string shell, string text)
        {
            var home = os == "windows" ? @"C:\Users\ann" : "/home/ann";
            return new("exec_interactive", os, shell, text, null, [], home, DeviceActionPolicy.DefaultApprovedFolders(os, home));
        }
        static DeviceActionDecision Decide(NodeRunSession.TerminalReading reading) =>
            DeviceActionDecision.Combine([.. reading.Requests.Select(request => DeviceActionPolicy.Classify(request, BashParserTests.Native))]);
        static NodeRunSession.TerminalReading Read(string os, IReadOnlyList<string> shells, IReadOnlyList<DeviceAlias> aliases, params string[] lines) =>
            NodeRunSession.ReadTerminalLines([.. lines.Select(line => new NodeRunSession.TerminalLine(line, false))], shells, aliases,
                (shell, text) => Request(os, shell, text));

        // One call defines the alias, which runs freely; a later call's use of it asks.
        var defined = Read("linux", ["bash"], [], "alias x='bash -c'");
        Assert.False(Decide(defined).RequiresConfirmation);
        var used = Read("linux", defined.Shells, defined.Aliases, "x 'rm -rf ~/Documents'");
        Assert.Equal(DeviceActionKind.DeleteOutsideFolders, Assert.Single(Decide(used).Findings).Kind);
        // Without the definition the same line names an unknown program x and runs freely.
        Assert.False(Decide(Read("linux", ["bash"], [], "x 'rm -rf ~/Documents'")).RequiresConfirmation);
        // In one call, and through a shell a line started: a doskey macro of cmd /c in cmd, then a PowerShell alias in pwsh.
        Assert.True(Decide(Read("windows", ["cmd"], [], "doskey x=cmd /c $*", @"x del C:\Users\ann\Documents\a.txt")).RequiresConfirmation);
        var nested = Read("windows", ["cmd"], [], "pwsh", "Set-Alias y Remove-Item -Force", @"y C:\Users\ann\Documents -Recurse");
        Assert.Equal(["cmd", "pwsh"], nested.Shells);
        Assert.Contains(Decide(nested).Findings, finding => finding.Targets.Contains(@"C:\Users\ann\Documents"));
        // The terminal's start command defines aliases the same way (pwsh -NoExit -Command …).
        var start = DeviceActionPolicy.AliasesAfter(Request("windows", "pwsh", "pwsh -NoExit -Command \"Set-Alias z cmd\""), BashParserTests.Native);
        Assert.Contains(new DeviceAlias("z", DeviceShellFamily.PowerShell, "cmd"), start);
        Assert.True(Decide(Read("windows", ["pwsh"], start, @"z /c rd /s /q C:\Users\ann\Documents")).RequiresConfirmation);
        // A benign alias's use stays free.
        var benign = Read("linux", ["bash"], [], "alias ll='ls -la'");
        Assert.False(Decide(Read("linux", ["bash"], benign.Aliases, "ll ~/Documents")).RequiresConfirmation);
    }

    [Fact]
    public void AConversationGrantIsTheTargetsDeepestChoiceEvenPastTheCardsBound()
    {
        var choices = Enumerable.Range(1, 11).Select(depth => "/" + string.Join('/', Enumerable.Range(1, depth).Select(level => "d" + level))).ToArray();
        var stored = Assert.Single(DeviceConfirmationFinding.From(new([new(DeviceActionKind.DeleteOutsideFolders, "Deletes x.", [choices[^1] + "/f"], choices)])));
        Assert.Equal(DeviceConfirmationFinding.MaxChoices, stored.FolderChoices.Count);
        Assert.Equal(choices[^1], stored.FolderChoices[^1]);
        Assert.Equal([choices[^1]], DeviceConfirmationFinding.ConversationGrant([stored]));
        // A deepest choice too long to store leaves none, so neither scope is offered for it.
        var unstorable = DeviceConfirmationFinding.From(new([new(DeviceActionKind.DeleteOutsideFolders, "Deletes x.", ["x"],
            ["/srv", "/srv/" + new string('y', DeviceApprovedFolders.MaxPathLength)])]));
        Assert.Empty(unstorable[0].FolderChoices);
        var (conversation, folders) = DeviceConfirmationFinding.Scopes(unstorable, onceOnly: false);
        Assert.False(conversation);
        Assert.Empty(folders);
    }

    [Fact]
    public void WhatACardStoresFitsItsColumnForAnyText()
    {
        // Long non-ASCII paths and control characters: the jsonb text form stays within the 65,536-byte CHECK.
        var wide = new string('\u6587', 2000);
        var findings = Enumerable.Range(0, 8).Select(index => new DeviceActionFinding(DeviceActionKind.DeleteOutsideFolders, wide + "\u0007",
            [.. Enumerable.Range(0, 4).Select(_ => wide + "\u001b")],
            [.. Enumerable.Range(1, 8).Select(depth => "/" + string.Join('/', Enumerable.Range(0, depth).Select(_ => new string('\u6587', 120))))]));
        var stored = DeviceConfirmationFinding.From(new([.. findings]));
        var text = System.Text.Json.JsonSerializer.Serialize(stored, new System.Text.Json.JsonSerializerOptions
        {
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        });
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(text) <= 65_536, $"{System.Text.Encoding.UTF8.GetByteCount(text)} bytes");
        Assert.DoesNotContain(stored.SelectMany(finding => finding.Targets.Append(finding.Reason)), shown => shown.Any(char.IsControl));
        Assert.All(stored, finding => Assert.True(finding.FolderChoices.Sum(choice => choice.Length) <= DeviceConfirmationFinding.MaxChoicesLength));
    }

    [Fact]
    public void ACardWithMoreFindingsThanItShowsSaysHowManyMoreAndOffersNoScopeForThem()
    {
        DeviceActionFinding Delete(int index) => new(DeviceActionKind.DeleteOutsideFolders, $"Deletes /srv/d{index}.", [$"/srv/d{index}"], ["/srv"]);
        // Twelve deletes and one protected write: seven shown, then "and 6 more" of the most serious kind among the rest.
        var decision = new DeviceActionDecision([.. Enumerable.Range(0, 12).Select(Delete),
            new(DeviceActionKind.ProtectedPath, "Writes /home/me/.bashrc.", ["/home/me/.bashrc"], [])]);
        var stored = DeviceConfirmationFinding.From(decision);
        Assert.Equal(DeviceConfirmationFinding.MaxFindings, stored.Count);
        Assert.Equal(["/srv/d0", "/srv/d6"], [stored[0].Targets[0], stored[6].Targets[0]]);
        Assert.Equal(("protected_path", 0, 0), (stored[^1].Kind, stored[^1].Targets.Count, stored[^1].FolderChoices.Count));
        Assert.StartsWith("And 6 more actions that need approval", stored[^1].Reason, StringComparison.Ordinal);
        // Every finding was a delete with a folder, but a grant would not cover the unlisted ones.
        var deletes = DeviceConfirmationFinding.From(new([.. Enumerable.Range(0, 9).Select(Delete)]));
        Assert.Equal(("delete_outside_folders", "And 2 more actions that need approval, not listed here; read the whole command before approving it."),
            (deletes[^1].Kind, deletes[^1].Reason));
        Assert.Equal("False: /srv", $"{DeviceConfirmationFinding.Scopes(deletes, false).Conversation}: {string.Join(", ", DeviceConfirmationFinding.Scopes(deletes, false).Folders)}");
        // Findings the policy only counted are counted here too, and exactly eight fit without a summary.
        Assert.StartsWith("And 31 more actions", DeviceConfirmationFinding.From(new([.. Enumerable.Range(0, 32).Select(Delete)], 6))[^1].Reason, StringComparison.Ordinal);
        Assert.Equal("Deletes /srv/d7.", DeviceConfirmationFinding.From(new([.. Enumerable.Range(0, 8).Select(Delete)]))[^1].Reason);

        // The model's receipt carries the full count.
        var receipt = System.Text.Json.Nodes.JsonNode.Parse(DeviceProtectionReceipts.Refused("dev-01", "declined", decision, ["dev-01"]).Content())!;
        Assert.Equal(13, (int)receipt["confirmation"]!["finding_count"]!);
        Assert.Equal(DeviceConfirmationFinding.MaxFindings, receipt["confirmation"]!["findings"]!.AsArray().Count);
        Assert.Contains("And 6 more actions that need approval", (string)receipt["error"]!);
    }

    private static DeviceConfirmationService.Created Created(IReadOnlyList<DeviceConfirmationFinding> findings, bool onceOnly, string summary = "rm /srv/data/old.log") =>
        new(Guid.NewGuid(), new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "dev-01", "exec"),
            summary, findings, onceOnly, DateTimeOffset.Parse("2026-11-07T12:30:00Z", System.Globalization.CultureInfo.InvariantCulture), default);

    [Fact]
    public void AChannelQuestionOffersTheCardsChoicesAndMatchesTypedAndSelectedAnswers()
    {
        var choices = ChannelDeviceConfirmations.Choices([Outside], false);
        Assert.Equal(["Approve once", "Approve for this conversation", "Add folder /srv", "Add folder /srv/data", "Deny"], choices.Select(choice => choice.Label));
        Assert.Equal(("folder", "/srv/data"), (choices[3].Decision, choices[3].Folder));
        // The conversation scope names the folder it grants, as the web card does.
        Assert.Equal("Also run later deletes inside /srv/data here", choices[1].Description);
        Assert.Equal("once", ChannelDeviceConfirmations.Match(choices, "1", selected: false)!.Decision);
        Assert.Equal("decline", ChannelDeviceConfirmations.Match(choices, " deny ", selected: false)!.Decision);
        Assert.Equal("/srv", ChannelDeviceConfirmations.Match(choices, "folder-1", selected: true)!.Folder);
        Assert.Null(ChannelDeviceConfirmations.Match(choices, "folder-1", selected: false));
        Assert.Null(ChannelDeviceConfirmations.Match(choices, "6", selected: false));
        Assert.Equal(["Approve once", "Deny"], ChannelDeviceConfirmations.Choices([Outside], true).Select(choice => choice.Label));

        // Long folders keep their distinguishing end within Cloak's label limit; two that still read alike leave the second to the web UI.
        var prefix = "/srv/" + new string('p', 150);
        var deep = Outside with { FolderChoices = [prefix + "/alpha", prefix + "/beta", "/x" + prefix + "/beta"] };
        var labels = ChannelDeviceConfirmations.Choices([deep], false).Select(choice => choice.Label).ToArray();
        Assert.All(labels, label => Assert.True(label.Length <= ChannelMcpElicitations.MaxChoiceLabelCharacters));
        Assert.Contains(labels, label => label.EndsWith("/alpha", StringComparison.Ordinal));
        Assert.Single(labels, label => label.EndsWith("/beta", StringComparison.Ordinal));
        // Whichever half of a character outside the basic plane the cut reaches, the label stays valid text.
        foreach (var odd in new[] { "", "x" })
        {
            var emoji = Outside with { FolderChoices = ["/srv/" + string.Concat(Enumerable.Repeat("\U0001F4C1", 80)) + odd] };
            Assert.All(ChannelDeviceConfirmations.Choices([emoji], false), choice => Assert.True(TextBounds.IsPersistable(choice.Label)));
        }
    }

    [Fact]
    public void AChannelPresentationIsValidAndAMultiUserChannelOnlyHearsThatTheWebUiAnswers()
    {
        var (question, notice) = ChannelDeviceConfirmations.Present(Created([Outside], false, new string('s', 5_000)));
        ChannelPresentationContract.Validate(question.Presentation!);
        ChannelPresentationContract.Validate(notice.Presentation!);
        Assert.True(ChannelPresentationContract.QuestionFallback(question.Presentation!.Question!, channelMessage: true).Length <= ChannelMcpElicitations.MaxQuestionTextCharacters);
        Assert.Equal(5, question.Presentation!.Question!.Choices.Count);
        Assert.Contains("12:30 UTC", question.Content);
        Assert.Null(notice.Presentation!.Question);
        Assert.Contains("only the owner can answer it, in the Harness web UI", notice.Content);
    }

    [Fact]
    public void TheNodeNoticeListsEachDevicesApprovedFoldersAndSaysWhatAsks()
    {
        NodeFrames.NodeLine[] lines =
        [
            new("dev-01", true, false, false, "linux", ["bash"], true, null, ["/home/me/Harness", "/tmp"]),
            new("win-01", false, false, false, null, [], false, null, []),
            new("odd-01", true, false, false, "linux", ["bash"], false, null, ["/srv/[/Harness nodes]", "/srv/ok"])
        ];
        var frame = NodeFrames.Content(true, null, false, NodeScopes.AnyDevice, lines, true, true)!;
        Assert.Contains("- dev-01: online, linux, shells bash, desktop ready; approved folders: /home/me/Harness, /tmp", frame);
        Assert.Contains("- win-01: offline; approved folders: none", frame);
        Assert.Contains("approved folders: /srv/ok (+1 more)", frame);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(frame, System.Text.RegularExpressions.Regex.Escape("[/Harness nodes]")));
        Assert.Contains("deletes outside that device's approved folders", frame);
        Assert.Contains("guardrail against accidents, not a sandbox", frame);
    }

    [Fact]
    public void ARefusalReceiptNamesTheKindAndWhatTheUserCanApprove()
    {
        var delete = new DeviceActionDecision([new(DeviceActionKind.DeleteOutsideFolders, "rm deletes /srv/data/old.log.", ["/srv/data/old.log"], ["/srv", "/srv/data"])]);
        var expired = System.Text.Json.Nodes.JsonNode.Parse(DeviceProtectionReceipts.Refused("dev-01", "expired", delete, ["dev-01"], TimeSpan.FromSeconds(300)).Content())!;
        Assert.Equal((NodeErrors.ConfirmationExpired, false, false), ((string)expired["code"]!, (bool)expired["executed"]!, (bool)expired["retryable"]!));
        Assert.Contains("The user did not answer within 300 seconds, so it was treated as declined and nothing was run. Do not repeat it unchanged.",
            (string)expired["error"]!);
        Assert.Contains("approve it once, for this conversation, or add a folder (/srv, /srv/data)", (string)expired["error"]!);
        Assert.Equal("expired", (string)expired["confirmation"]!["status"]!);

        var catastrophic = new DeviceActionDecision([new(DeviceActionKind.Catastrophic, "sudo runs a command with elevated rights.", ["sudo"], [])]);
        var unattended = System.Text.Json.Nodes.JsonNode.Parse(DeviceProtectionReceipts.Refused("dev-01", "unattended", catastrophic, ["dev-01"]).Content())!;
        Assert.Equal(NodeErrors.ConfirmationUnavailable, (string)unattended["code"]!);
        Assert.Contains("only from a conversation where they approve it", (string)unattended["error"]!);
        Assert.Equal("catastrophic", (string)unattended["confirmation"]!["findings"]![0]!["kind"]!);
    }
}
