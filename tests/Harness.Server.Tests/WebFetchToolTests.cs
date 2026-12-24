using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

public sealed class WebFetchToolTests
{
    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("127.255.255.254")]
    [InlineData("10.0.0.1")]
    [InlineData("10.255.255.255")]
    [InlineData("172.16.0.1")]
    [InlineData("172.31.255.254")]
    [InlineData("192.168.1.10")]
    [InlineData("169.254.169.254")]
    [InlineData("169.254.0.1")]
    [InlineData("100.64.0.1")]
    [InlineData("100.127.255.254")]
    [InlineData("0.0.0.0")]
    [InlineData("0.1.2.3")]
    [InlineData("192.0.0.8")]
    [InlineData("192.0.2.1")]
    [InlineData("198.18.0.1")]
    [InlineData("198.51.100.7")]
    [InlineData("203.0.113.9")]
    [InlineData("224.0.0.1")]
    [InlineData("239.255.255.250")]
    [InlineData("240.0.0.1")]
    [InlineData("255.255.255.255")]
    [InlineData("::")]
    [InlineData("::1")]
    [InlineData("::127.0.0.1")]
    [InlineData("::ffff:127.0.0.1")]
    [InlineData("::ffff:10.1.2.3")]
    [InlineData("::ffff:169.254.169.254")]
    [InlineData("::ffff:100.64.0.1")]
    [InlineData("::ffff:192.168.0.1")]
    [InlineData("64:ff9b::7f00:1")]
    [InlineData("64:ff9b::a9fe:a9fe")]
    [InlineData("64:ff9b:1::a00:1")]
    [InlineData("2002:7f00:1::1")]
    [InlineData("2002:a9fe:a9fe::1")]
    [InlineData("2002:c0a8:101::1")]
    [InlineData("fc00::1")]
    [InlineData("fd00:ec2::254")]
    [InlineData("fd12:3456:789a::1")]
    [InlineData("fe80::1")]
    [InlineData("febf::1")]
    [InlineData("fec0::1")]
    [InlineData("ff02::1")]
    [InlineData("ff05::1:3")]
    [InlineData("100::1")]
    [InlineData("2001::1")]
    [InlineData("2001:2::1")]
    [InlineData("2001:db8::1")]
    [InlineData("3fff::1")]
    public void GuardRejectsEveryNonPublicRangeIncludingEmbeddedIPv4Forms(string address) =>
        Assert.False(WebFetchAddressPolicy.IsPublic(IPAddress.Parse(address)), address);

    [Theory]
    [InlineData("8.8.8.8")]
    [InlineData("1.1.1.1")]
    [InlineData("93.184.215.14")]
    [InlineData("100.63.255.255")]
    [InlineData("100.128.0.1")]
    [InlineData("172.15.255.255")]
    [InlineData("172.32.0.1")]
    [InlineData("192.169.0.1")]
    [InlineData("223.255.255.254")]
    [InlineData("2606:4700:4700::1111")]
    [InlineData("2001:4860:4860::8888")]
    [InlineData("2a00:1450:4001:80b::200e")]
    [InlineData("::ffff:8.8.8.8")]
    [InlineData("64:ff9b::808:808")]
    [InlineData("2002:808:808::1")]
    public void GuardAdmitsGlobalUnicastAddresses(string address) =>
        Assert.True(WebFetchAddressPolicy.IsPublic(IPAddress.Parse(address)), address);

    [Fact]
    public void ArgumentsAcceptTheAdvertisedFields()
    {
        Assert.True(WebFetchTool.TryParseArguments(
            """{"url":"https://example.org/docs/a b?x=1#part","start":10,"refresh":true}""", out var arguments, out var error), error);
        Assert.Equal("https://example.org/docs/a%20b?x=1#part", arguments!.Url.AbsoluteUri);
        Assert.Equal(10, arguments.Start);
        Assert.True(arguments.Refresh);
        Assert.True(WebFetchTool.TryParseArguments("""{"url":"http://example.org"}""", out arguments, out error), error);
        Assert.Equal(0, arguments!.Start);
        Assert.False(arguments.Refresh);
    }

    [Theory]
    [InlineData("""{"url":"file:///etc/passwd"}""", "other schemes")]
    [InlineData("""{"url":"ftp://example.org/x"}""", "other schemes")]
    [InlineData("""{"url":"data:text/html,hi"}""", "other schemes")]
    [InlineData("""{"url":"javascript:alert(1)"}""", "other schemes")]
    [InlineData("""{"url":"example.org/page"}""", "absolute http or https")]
    [InlineData("""{"url":"https://user:secret@example.org/"}""", "credentials")]
    [InlineData("""{"url":"https://token@example.org/"}""", "credentials")]
    [InlineData("""{"url":""}""", "1–2048")]
    [InlineData("""{"url":7}""", "url must be a string")]
    [InlineData("""{}""", "requires url")]
    [InlineData("""{"url":"https://example.org","start":-1}""", "non-negative")]
    [InlineData("""{"url":"https://example.org","start":"5"}""", "non-negative")]
    [InlineData("""{"url":"https://example.org","refresh":"yes"}""", "boolean")]
    [InlineData("""{"url":"https://example.org","url":"https://example.com"}""", "repeat 'url'")]
    [InlineData("""{"url":"https://example.org","max_bytes":5}""", "does not accept 'max_bytes'; accepted fields: url, start, refresh")]
    [InlineData("""{"url":"https://example.org","Authorization: Bearer x":5}""", "does not accept an unrecognized field")]
    [InlineData("""[]""", "JSON object")]
    public void ArgumentsRejectUnsafeOrMalformedInputBeforeAnyRequest(string json, string expected)
    {
        Assert.False(WebFetchTool.TryParseArguments(json, out var arguments, out var error));
        Assert.Null(arguments);
        Assert.Contains(expected, error, StringComparison.Ordinal);
        Assert.EndsWith("No request was sent.", error, StringComparison.Ordinal);
        Assert.DoesNotContain("secret", error, StringComparison.Ordinal);
    }

    [Fact]
    public void UrlLengthIsBoundedBeforeAndAfterNormalization()
    {
        var limit = "https://example.org/" + new string('a', WebFetchTool.MaximumUrlLength - 20);
        Assert.True(WebFetchTool.TryParseUrl(limit, out _, out _));
        Assert.False(WebFetchTool.TryParseUrl(limit + "a", out _, out var reason));
        Assert.Contains("2048", reason, StringComparison.Ordinal);
        // Escaping can lengthen a URL past the bound after parsing.
        var expands = "https://example.org/" + new string(' ', WebFetchTool.MaximumUrlLength / 2) + "x";
        Assert.False(WebFetchTool.TryParseUrl(expands, out _, out reason));
        Assert.Contains("normalization", reason, StringComparison.Ordinal);
    }

    private static HtmlMarkdown.Result Convert(string html, string url = "https://docs.example.com/guide/widget/index.html") =>
        HtmlMarkdown.Convert(html, new Uri(url), WebFetchService.MaximumContentChars, TestContext.Current.CancellationToken);

    [Fact]
    public void DocumentationPageKeepsMainContentAndDropsPageChrome()
    {
        const string html = """
            <!DOCTYPE html>
            <html lang="en"><head>
              <meta charset="utf-8"><title>Configure  the   widget &amp; friends | Example Docs</title>
              <style>body { color: red; }</style>
              <script>document.write("<p>tracked</p>");</script>
            </head><body>
              <header class="site-header"><a href="/">Example</a> <nav><a href="/docs">Docs</a></nav></header>
              <div class="layout">
                <aside class="sidebar"><ul><li><a href="/a">Sidebar A</a></li></ul></aside>
                <main id="content">
                  <nav class="breadcrumbs"><a href="/docs">Docs</a> / Widget</nav>
                  <h1>Configure the <code>widget</code></h1>
                  <p>The <strong>widget</strong> reads its settings from
                     <a href="config/settings.html#top">settings files</a> and
                     <em>environment variables</em>. See also <a href="https://other.example/x(y)">other docs</a>.</p>
                  <h2 id="install">Install</h2>
                  <pre><code class="language-bash">npm install widget
            widget --init  # creates widget.json
            </code></pre>
                  <p>Then run <code>widget `serve`</code>.</p>
                  <ul>
                    <li>First item</li>
                    <li>Second item with <a href="/two">a link</a>
                      <ol start="3"><li>Nested three</li><li>Nested four</li></ol>
                    </li>
                  </ul>
                  <blockquote><p>Note: quoting is supported.</p><p>Second paragraph.</p></blockquote>
                  <table>
                    <thead><tr><th>Option</th><th>Default</th></tr></thead>
                    <tbody>
                      <tr><td><code>port</code></td><td>8080</td></tr>
                      <tr><td>host | name</td><td><a href="/hosts">localhost</a></td></tr>
                    </tbody>
                  </table>
                  <p><img src="/img/diagram.png" alt="Architecture diagram"> <img src="/spacer.gif" alt=""></p>
                  <div hidden>Hidden text</div><span class="sr-only">(opens in a new tab)</span><button>Copy</button>
                  <hr>
                  <dl><dt>Term</dt><dd>Definition text.</dd></dl>
                </main>
              </div>
              <footer>Copyright 2026 Example</footer>
              <script src="/app.js"></script>
            </body></html>
            """;

        var result = Convert(html);

        Assert.Equal("Configure the widget & friends | Example Docs", result.Title);
        Assert.False(result.Truncated);
        Assert.False(result.LittleText);
        Assert.Equal("""
            # Configure the `widget`

            The **widget** reads its settings from [settings files](https://docs.example.com/guide/widget/config/settings.html#top) and *environment variables*. See also [other docs](https://other.example/x%28y%29).

            ## Install

            ```bash
            npm install widget
            widget --init  # creates widget.json
            ```

            Then run `` widget `serve` ``.

            - First item
            - Second item with [a link](https://docs.example.com/two)
              3. Nested three
              4. Nested four

            > Note: quoting is supported.
            >
            > Second paragraph.

            | Option | Default |
            | --- | --- |
            | `port` | 8080 |
            | host \| name | [localhost](https://docs.example.com/hosts) |

            ![Architecture diagram](https://docs.example.com/img/diagram.png)

            ---

            **Term**
              Definition text.
            """.ReplaceLineEndings("\n"), result.Markdown);
    }

    [Fact]
    public void PageWithoutMainUsesADominantArticleAndKeepsItsHeader()
    {
        var result = Convert("""
            <html><head><title>Blog</title></head><body>
            <div role="banner"><a href="/">Home</a></div>
            <header><h1>Site name</h1></header>
            <article><header><h2>Post title</h2><p>By someone</p></header>
            <p>Paragraph one has <b> spaced bold </b>and <i>italic</i> text.<br>After break.</p>
            <p>Entities: &lt;tag&gt; &amp;amp; &copy; &#x1F600; done</p>
            <ul><li><p>Item one</p><p>still item one</p></li><li>Item two<ul><li>deep a<ul><li>deeper b</li></ul></li></ul></li></ul>
            <pre>
              indented code

            after blank</pre>
            </article>
            <div class="comments"><p>Short comment.</p></div>
            <footer><p>Site footer</p></footer>
            </body></html>
            """);

        Assert.Equal("""
            ## Post title

            By someone

            Paragraph one has **spaced bold** and *italic* text.
            After break.

            Entities: <tag> &amp; © 😀 done

            - Item one
              still item one
            - Item two
              - deep a
                - deeper b

            ```
              indented code

            after blank
            ```
            """.ReplaceLineEndings("\n"), result.Markdown);
    }

    // A wiki puts its language switcher into <main> without navigation markup; hreflang still says what the links are.
    [Fact]
    public void ALongLanguageSwitcherInsideTheContentIsNamedInsteadOfListed()
    {
        string List(params string[] languages) => "<ul>" + string.Concat(languages.Select((language, index) =>
            $"""<li class="x"> <a hreflang="{language}" href="https://{language}.example.org/{index}"><span>Name {index}</span></a></li>""")) + "</ul>";
        string Markdown(string list) => Convert($"<html><body><main><h1>Beagle</h1>{list}<p>Prose.</p></main></body></html>").Markdown;

        Assert.Equal("# Beagle\n\n(5 links to other language versions left out)\n\nProse.", Markdown(List("de", "fr", "it", "pl", "sv")).Trim());
        // Content stays: a few languages, a list of articles in one language, a list that says more than the links.
        Assert.Contains("https://de.example.org/0", Markdown(List("de", "fr", "it", "pl")));
        Assert.Contains("https://en.example.org/4", Markdown(List("en", "en", "en", "en", "en")));
        Assert.Contains("https://de.example.org/0", Markdown(List("de", "fr", "it", "pl", "sv").Replace("Name 0</span></a>", "Name 0</span></a> (draft)", StringComparison.Ordinal)));
    }

    [Fact]
    public void BodyFallbackRemovesPageChromeButKeepsLayoutTableContent()
    {
        var result = Convert("""
            <html><body><header>Top bar</header>
            <table width="100%"><tr><td><h1>Old site</h1><p>Main text in a layout table.</p><ul><li>a</li></ul></td></tr></table>
            <p>Unclosed one<p>Unclosed two<div>block<span>span text</div> after
            <table><tr><td>a<td>b<tr><td>c<td>d</table>
            <a href="javascript:alert(1)">js link</a> <a href="mailto:a@b.example">mail</a> <a href="#sec">anchor</a>
            <a href="/x"><img src="/i.png" alt="pic"></a> <a href="/empty"></a>
            <footer>Bottom bar</footer></body></html>
            """);

        Assert.Equal("""
            # Old site

            Main text in a layout table.

            - a

            Unclosed one

            Unclosed two

            blockspan text

            after

            | a | b |
            | --- | --- |
            | c | d |

            js link [mail](mailto:a@b.example) anchor [![pic](https://docs.example.com/i.png)](https://docs.example.com/x)
            """.ReplaceLineEndings("\n"), result.Markdown);
    }

    [Fact]
    public void LongCellsReadAsProseInFullAndHiddenTablePartsAreLeftOut()
    {
        // A forum page: a layout table whose cells hold only paragraphs. Nothing of a long post is lost.
        var post = string.Join(' ', Enumerable.Range(0, 900).Select(index => $"word{index}"));
        var forum = Convert($"<body><table><tr><td>Author</td><td><p>{post}</p><p>Last paragraph.</p></td></tr></table></body>");
        Assert.Contains("word899\n\nLast paragraph.", forum.Markdown, StringComparison.Ordinal);
        Assert.False(forum.Truncated);

        // Little text, long links: the cell stays a cell and keeps every link.
        var links = string.Concat(Enumerable.Range(0, 100).Select(index => $"<a href=\"/reference/topic/{index}\">{index}</a> "));
        var index = Convert($"<body><table><tr><th>Topic</th><th>Pages</th></tr><tr><td>A</td><td>{links}</td></tr></table></body>");
        Assert.Contains("| A | [0](", index.Markdown, StringComparison.Ordinal);
        Assert.EndsWith("/reference/topic/99) |", index.Markdown, StringComparison.Ordinal);
        Assert.False(index.Truncated);

        var hidden = Convert("""
            <body><table><caption style="display:none">Hidden caption</caption>
            <tr><th>Name</th><th hidden>Internal</th><th>Price</th></tr>
            <tr><td>A</td><td hidden>x1</td><td>1</td></tr>
            <tr style="display:none"><td>Template</td><td>y</td><td>0</td></tr>
            <tbody aria-hidden="true"><tr><td>Copy</td><td>2</td></tr></tbody></table></body>
            """);
        Assert.Equal("| Name | Price |\n| --- | --- |\n| A | 1 |", hidden.Markdown);
    }

    [Fact]
    public void AnEmptyCommentHidesNothingAndPreDropsAWindowsFirstLineBreak()
    {
        Assert.Equal("One Two Three", Convert("<body><p>One <!-->Two <!--->Three<!-- gone --></p></body>").Markdown);
        Assert.Equal("```\ncode\n```", Convert("<body><pre>\r\ncode\r\n</pre></body>").Markdown);
    }

    [Fact]
    public void ScriptOnlyPageIsReportedAsLittleText()
    {
        var result = Convert("""<!doctype html><html><head><title>App</title><script src="/bundle.js"></script></head><body><div id="root"></div><noscript>Enable JavaScript.</noscript></body></html>""");
        Assert.Equal("", result.Markdown);
        Assert.Equal("App", result.Title);
        Assert.True(result.LittleText);
    }

    [Fact]
    public void ConvertedTextIsAlwaysPersistable()
    {
        var result = Convert("<p>nul &#0; and lone &#xD800; and raw \0 here</p>");
        Assert.True(TextBounds.IsPersistable(result.Markdown));
        Assert.DoesNotContain('\0', result.Markdown);
        Assert.Equal("x�y�", TextBounds.Repair("x\uD800y\0"));
    }

    [Theory]
    [InlineData("<div>", 100_000)]
    [InlineData("<b>", 200_000)]
    [InlineData("<ul><li>", 50_000)]
    [InlineData("<table><tr><td>", 50_000)]
    [InlineData("<blockquote>", 100_000)]
    public void AdversarialNestingIsDepthCappedAndLinearWithoutStackOverflow(string open, int repeat)
    {
        var html = new StringBuilder();
        for (var index = 0; index < repeat; index++) html.Append(open);
        html.Append("deep text");
        var watch = Stopwatch.StartNew();
        var result = Convert(html.ToString());
        Assert.InRange(watch.Elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(10));
        Assert.Contains("deep text", result.Markdown, StringComparison.Ordinal);
        Assert.True(TextBounds.IsPersistable(result.Markdown));
    }

    // 4 MiB (the download cap) of tags against an open stack at its MaxDepth cap. End tags and
    // start tags that are refused or not pushed are not all charged to the node budget, so each
    // must not walk the stack: before the fix the floods below took 1-28 s each (Debug build).
    [Theory]
    [InlineData("", 257, "</x>", true)]
    [InlineData("", 257, "</div>", true)]
    [InlineData("", 256, "<li>", true)]
    [InlineData("", 255, "<head>", true)]
    [InlineData("", 256, "<body>", false)] // the (empty) body element becomes the page root
    [InlineData("", 256, "<title></title>", true)]
    [InlineData("<li><ul>", 254, "<li>", true)]
    [InlineData("<td><tr>", 254, "<td>", true)]
    [InlineData("<p><button>", 254, "<div>", false)] // form controls are dropped
    public void TagFloodsAgainstAFullOpenStackStayLinear(string head, int spans, string item, bool keepsText)
    {
        var html = new StringBuilder(head);
        for (var index = 0; index < spans; index++) html.Append("<span>");
        html.Append("deep text");
        while (html.Length + item.Length <= 4 * 1024 * 1024) html.Append(item);
        var watch = Stopwatch.StartNew();
        var result = Convert(html.ToString());
        Assert.InRange(watch.Elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(10));
        Assert.Equal(keepsText, result.Markdown.Contains("deep text", StringComparison.Ordinal));
        Assert.True(TextBounds.IsPersistable(result.Markdown));
    }

    [Fact]
    public void NodeAndCharacterCapsTruncateExplicitly()
    {
        var nodes = new StringBuilder();
        for (var index = 0; index <= HtmlMarkdown.MaxNodes; index++) nodes.Append("<p>x");
        Assert.True(Convert(nodes.ToString()).Truncated);

        var words = new StringBuilder("<p>");
        while (words.Length < WebFetchService.MaximumContentChars + 100) words.Append("word ");
        var capped = Convert(words.ToString());
        Assert.True(capped.Truncated);
        Assert.Equal(WebFetchService.MaximumContentChars, capped.Markdown.Length);
    }

    [Fact]
    public void ConversionHonoursCancellation()
    {
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        var html = string.Concat(Enumerable.Repeat("<p>text</p>", 10_000));
        Assert.ThrowsAny<OperationCanceledException>(() =>
            HtmlMarkdown.Convert(html, new Uri("https://example.org/"), 1_000_000, cancelled.Token));
    }

    [Theory]
    [InlineData(null, "<meta charset=\"windows-1252\">café", "café")]
    [InlineData("iso-8859-1", "café \u0080", "café €")]
    [InlineData("utf-8", "café", "café")]
    [InlineData(null, "café", "café")]
    [InlineData("not-a-charset", "café", "café")]
    // .NET refuses UTF-7 (NotSupportedException); "+-" would decode to "+" under UTF-7.
    [InlineData("utf-7", "café +-", "café +-")]
    [InlineData(null, "<meta charset=\"utf-7\">x +-", "x +-")]
    // A page whose <meta> can be read as ASCII is not UTF-16, whatever it says (the HTML standard reads it as UTF-8).
    [InlineData(null, "<meta charset=\"utf-16\">plain", "plain")]
    [InlineData(null, "<meta charset=\"utf-16be\">plain", "plain")]
    public void DecodingFollowsBomHeaderThenMetaThenUtf8(string? charset, string text, string expected)
    {
        var bytes = charset is "iso-8859-1" || text.StartsWith("<meta", StringComparison.Ordinal)
            ? Encoding.Latin1.GetBytes(text)
            : Encoding.UTF8.GetBytes(text);
        Assert.EndsWith(expected, WebFetchService.Decode(bytes, charset, html: true), StringComparison.Ordinal);
        Assert.Equal("ü", WebFetchService.Decode([0xEF, 0xBB, 0xBF, 0xC3, 0xBC], "iso-8859-1", html: false));
    }

    private static WebFetchDocument Document(string content) => new("https://example.org/a", "https://example.org/b",
        200, "text/plain", "text", null, content, false, false, false, DateTimeOffset.UnixEpoch);

    [Fact]
    public void PaginationReassemblesExactlyAndPrefersLineBreaks()
    {
        var text = new StringBuilder();
        for (var line = 0; text.Length < 3 * WebFetchService.PageBytes; line++)
            text.Append("line ").Append(line).Append(" é😀 text\n");
        var content = text.ToString();
        var rebuilt = new StringBuilder();
        int? start = 0;
        var pages = 0;
        while (start is { } next)
        {
            using var page = JsonDocument.Parse(WebFetchService.Page(Document(content), next, cached: false));
            var root = page.RootElement;
            var piece = root.GetProperty("content").GetString()!;
            Assert.True(Encoding.UTF8.GetByteCount(piece) <= WebFetchService.PageBytes);
            Assert.Equal(content.Length, root.GetProperty("total_chars").GetInt32());
            Assert.Equal(next, root.GetProperty("start").GetInt32());
            rebuilt.Append(piece);
            // The last page has no next_start.
            start = root.TryGetProperty("next_start", out var nextStart) ? nextStart.GetInt32() : null;
            if (start is not null) Assert.EndsWith("\n", piece, StringComparison.Ordinal);
            pages++;
        }
        Assert.Equal(content, rebuilt.ToString());
        Assert.InRange(pages, 4, 6);
    }

    [Fact]
    public void PaginationNeverSplitsSurrogatesAndRejectsAStartPastTheEnd()
    {
        var content = string.Concat(Enumerable.Repeat("😀", WebFetchService.PageBytes)); // no line breaks
        using var first = JsonDocument.Parse(WebFetchService.Page(Document(content), 0, cached: true));
        var next = first.RootElement.GetProperty("next_start").GetInt32();
        Assert.Equal(WebFetchService.PageBytes / 2, next); // 4 UTF-8 bytes per 2 UTF-16 units
        Assert.True(first.RootElement.GetProperty("cached").GetBoolean());
        using var middle = JsonDocument.Parse(WebFetchService.Page(Document(content), 1, cached: false));
        Assert.Equal(2, middle.RootElement.GetProperty("start").GetInt32());
        Assert.True(TextBounds.IsPersistable(middle.RootElement.GetProperty("content").GetString()));

        var failure = Assert.Throws<WebFetchException>(() => WebFetchService.Page(Document(content), content.Length, cached: false));
        Assert.Equal("invalid_start", failure.Code);
        using var empty = JsonDocument.Parse(WebFetchService.Page(Document(""), 0, cached: false));
        Assert.Equal("", empty.RootElement.GetProperty("content").GetString());
        Assert.Contains("no readable text", empty.RootElement.GetProperty("note").GetString(), StringComparison.Ordinal);
    }
}
