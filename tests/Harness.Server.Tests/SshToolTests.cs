using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

public sealed class SshToolTests
{
    private static SshHostRecord Host(string name, string address, string[]? tags = null, bool enabled = true, bool pinned = true) => new(
        Guid.NewGuid(), name, address, 22, "admin", Guid.NewGuid(), "fleet", "routeros", tags ?? [], "notes for " + name, enabled,
        pinned ? new SshHostKeyPin("ssh-ed25519", new byte[51], "SHA256:" + new string('A', 43), DateTimeOffset.UtcNow) : null,
        null, null, null, null, 1, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);

    private static readonly SshHostRecord[] Fleet =
    [
        Host("mikrotik-core", "172.16.8.1", ["mikrotik", "core"]),
        Host("mikrotik-shed", "172.16.9.4", ["mikrotik"]),
        Host("nas", "nas.lan", ["linux"]),
        Host("old", "172.16.8.1", [], enabled: false),
    ];

    [Fact]
    public void ParsesListAndRunWithTheirOwnFields()
    {
        Assert.True(SshTool.TryParseArguments("""{"action":"list"}""", out var list, out _));
        Assert.Equal(SshTool.ListAction, list!.Action);
        Assert.Null(list.Match);
        Assert.True(SshTool.TryParseArguments("""{"action":"list","match":"tag:mikrotik"}""", out list, out _));
        Assert.Equal("tag:mikrotik", list!.Match);
        Assert.True(SshTool.TryParseArguments("""{"action":"run","targets":["tag:mikrotik"],"command":"/system package update check-for-updates"}""", out var run, out _));
        Assert.Equal(SshTool.DefaultTimeoutSeconds, run!.TimeoutSeconds);
        Assert.Equal(["tag:mikrotik"], run.Targets);
        Assert.True(SshTool.TryParseArguments("""{"action":"run","targets":["nas"],"command":"uptime","timeout_seconds":900}""", out run, out _));
        Assert.Equal(900, run!.TimeoutSeconds);
    }

    [Theory]
    [InlineData("""{"action":"list","command":"x"}""", "list does not accept 'command'")]
    [InlineData("""{"action":"run","match":"x","targets":["a"],"command":"x"}""", "run does not accept 'match'")]
    [InlineData("""{"action":"run","command":"x"}""", "run requires targets")]
    [InlineData("""{"action":"run","targets":[],"command":"x"}""", "run requires targets")]
    [InlineData("""{"action":"run","targets":["a"]}""", "run requires command")]
    [InlineData("""{"action":"run","targets":["a"],"command":"   "}""", "run requires command")]
    [InlineData("""{"action":"run","targets":["a"],"command":"x","timeout_seconds":"60"}""", "a JSON number, not a string")]
    [InlineData("""{"action":"run","targets":["a"],"command":"x","timeout_seconds":901}""", "timeout_seconds must be")]
    [InlineData("""{"action":"exec"}""", "requires action")]
    [InlineData("""[]""", "must be a JSON object")]
    public void RefusesMalformedArgumentsSayingNothingRan(string json, string expected)
    {
        Assert.False(SshTool.TryParseArguments(json, out _, out var error));
        Assert.Contains(expected, error);
        Assert.EndsWith("Nothing was run.", error);
    }

    [Fact]
    public void ResolvesNamesTagsAllAndUniqueAddresses()
    {
        var tag = SshTool.ResolveTargets(["tag:mikrotik", "mikrotik-core"], Fleet);
        Assert.Null(tag.Error);
        Assert.Equal(["mikrotik-core", "mikrotik-shed"], tag.Hosts.Select(host => host.Name));

        var address = SshTool.ResolveTargets(["NAS.LAN"], Fleet);
        Assert.Equal(["nas"], address.Hosts.Select(host => host.Name));
        Assert.Contains("is host nas", Assert.Single(address.Notes));

        // Disabled hosts are kept and reported per host, not silently dropped.
        Assert.Equal(4, SshTool.ResolveTargets(["all"], Fleet).Hosts.Count);
    }

    [Fact]
    public void RefusesUnknownAndAmbiguousTargetsBeforeAnythingRuns()
    {
        var ambiguous = SshTool.ResolveTargets(["172.16.8.1"], Fleet);
        Assert.Empty(ambiguous.Hosts);
        Assert.Contains("several hosts (mikrotik-core, old)", ambiguous.Error);

        var unknown = SshTool.ResolveTargets(["nas", "mikrotik"], Fleet);
        Assert.Empty(unknown.Hosts);
        Assert.Contains("Did you mean mikrotik-core, mikrotik-shed?", unknown.Error);

        var tag = SshTool.ResolveTargets(["tag:switch"], Fleet);
        Assert.Contains("No host has tag 'switch'", tag.Error);
        Assert.Contains("mikrotik (2)", tag.Error);
    }

    [Fact]
    public void ListsWithoutKeysAndFiltersByTagOrAddress()
    {
        using var all = JsonDocument.Parse(SshTool.List(Fleet, null));
        Assert.Equal(4, all.RootElement.GetProperty("total").GetInt32());
        Assert.DoesNotContain("SHA256", all.RootElement.GetRawText());
        var first = all.RootElement.GetProperty("hosts")[0];
        Assert.Equal("admin@172.16.8.1:22", first.GetProperty("target").GetString());
        Assert.Equal("ready", first.GetProperty("state").GetString());
        Assert.Equal("disabled", all.RootElement.GetProperty("hosts")[3].GetProperty("state").GetString());

        using var tagged = JsonDocument.Parse(SshTool.List(Fleet, "tag:mikrotik"));
        Assert.Equal(2, tagged.RootElement.GetProperty("total").GetInt32());
        using var byIp = JsonDocument.Parse(SshTool.List(Fleet, "172.16.9.4"));
        Assert.Equal("mikrotik-shed", byIp.RootElement.GetProperty("hosts")[0].GetProperty("name").GetString());
    }

    [Fact]
    public void TheFrameListsEnabledHostsOrSummarisesTags()
    {
        Assert.Null(SshTool.FrameContent([]));
        Assert.Null(SshTool.FrameContent([Host("off", "10.0.0.1", enabled: false)]));
        var frame = SshTool.FrameContent(Fleet)!;
        Assert.StartsWith(SshFrames.BlockOpen, frame);
        Assert.EndsWith(SshFrames.BlockClose, frame);
        Assert.Contains("- mikrotik-core: admin@172.16.8.1:22, routeros, tags mikrotik/core", frame);
        Assert.DoesNotContain("- old:", frame);
        Assert.DoesNotContain("notes for", frame);
        Assert.Contains("(host key not confirmed", SshTool.FrameContent([Host("new", "10.0.0.2", pinned: false)]));

        var many = Enumerable.Range(0, SshTool.FrameHosts + 1).Select(index => Host($"h{index}", $"10.0.1.{index}", ["edge"])).ToArray();
        var summary = SshTool.FrameContent(many)!;
        Assert.Contains($"{SshTool.FrameHosts + 1} hosts; tags: edge ({SshTool.FrameHosts + 1})", summary);
        Assert.True(summary.Length < RuntimeStatusFrames.MaximumContentLength);
        var full = Enumerable.Range(0, SshTool.FrameHosts).Select(index => Host(new string('a', 60) + index, new string('b', 240) + index, ["tag-" + index])).ToArray();
        var bounded = SshTool.FrameContent(full)!;
        Assert.True(bounded.Length < RuntimeStatusFrames.MaximumContentLength);
        Assert.Contains($"{SshTool.FrameHosts} hosts; tags:", bounded);
    }

    [Fact]
    public void BindingToolCatalogCoversEveryKnownTool()
    {
        // Every known tool but team: a channel conversation is a root, and team is a member's tool.
        var known = HarnessToolCatalog.KnownTools.Select(tool => tool.Name).Where(name => name != SubagentTools.TeamName).ToHashSet();
        Assert.Equal(known.Order(), ChannelToolSwitches.Names.Order());
        Assert.All(ChannelToolSwitches.Catalog, entry => Assert.False(string.IsNullOrWhiteSpace(entry.Label)));
    }

    [Fact]
    public void BindingToolSwitchesNormalizeAndRefuseUnknownNames()
    {
        Assert.Equal([ExecTool.Name, SshTool.Name], ChannelToolSwitches.Normalize([SshTool.Name, ExecTool.Name, SshTool.Name], out var error));
        Assert.Null(error);
        Assert.Empty(ChannelToolSwitches.Normalize(["rm_rf"], out error));
        Assert.Contains("'rm_rf' is not a tool", error);
        // A JSON null entry is refused, not dropped.
        Assert.Empty(ChannelToolSwitches.Normalize([ExecTool.Name, null!], out error));
        Assert.Contains("is not a tool", error);
        Assert.Empty(ChannelToolSwitches.Normalize(null, out error));
        Assert.Null(error);
    }

    [Fact]
    public void ASwitchedOffToolIsLeftOutAndRefusedAtDispatch()
    {
        var disabled = ChannelToolSwitches.Set([ExecTool.Name, SshTool.Name]);
        var tools = ChannelToolSwitches.Without(HarnessToolCatalog.ForConversation(false, true, sshTools: true), disabled);
        Assert.DoesNotContain(tools, tool => tool.Name is ExecTool.Name or SshTool.Name);
        Assert.Contains(tools, tool => tool.Name == FileTools.ReadName);
        Assert.Same(HarnessToolCatalog.All, ChannelToolSwitches.Without(HarnessToolCatalog.All, ChannelToolSwitches.Empty));

        var subject = new ToolPolicySubject(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "/w", DisabledTools: disabled);
        var refusal = ChannelToolsPolicy.Evaluate(subject, new(ExecTool.Name, "ls", [])).Refusal;
        Assert.Equal(ChannelToolsPolicy.PolicyName, refusal?.Policy);
        Assert.Contains("switched it off for this channel", refusal!.Content);
        Assert.Null(ChannelToolsPolicy.Evaluate(subject, new(FileTools.ReadName, null, [])).Refusal);
        Assert.Null(ChannelToolsPolicy.Evaluate(subject with { DisabledTools = null }, new(ExecTool.Name, "ls", [])).Refusal);
    }

    [Fact]
    public void TheSshToolIsOfferedAfterDeviceToolsOnlyWithHosts()
    {
        Assert.DoesNotContain(HarnessToolCatalog.ForConversation(false, false), tool => tool.Name == SshTool.Name);
        var withSsh = HarnessToolCatalog.ForConversation(false, false, nodeTools: true, sshTools: true);
        Assert.Equal(SshTool.Name, withSsh[^1].Name);
        Assert.Contains(HarnessToolCatalog.ForConversation(true, false, sshTools: true), tool => tool.Name == SshTool.Name);
    }
}
