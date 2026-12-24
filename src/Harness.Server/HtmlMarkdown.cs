using System.Net;
using System.Text;

// Converts untrusted HTML into readable markdown for web_fetch. It runs inside Core,
// so the work must stay linear in the input and bounded in depth: a tokenizer feeds a
// simplified HTML tree builder whose open-element stack is capped at MaxDepth (as
// browsers cap DOM depth), every scope search is bounded by that cap, and the node
// count is capped. Text-node merging, repeated subtree scans and unbounded recursion
// are deliberately absent. This is not a spec-complete HTML5 parser: misnested markup
// is repaired approximately, which is enough for reading main text, headings, links,
// lists, tables and code.
internal static class HtmlMarkdown
{
    internal const int MaxDepth = 256;
    internal const int MaxNodes = 250_000;
    private const int MaxAttributeValueLength = 4_096;
    private const int MaxTitleLength = 300;
    private const int MaxTableColumns = 64;
    private const int MinLanguageVersions = 5; // a shorter language list costs less than it is worth leaving out
    private const int MaxCellText = 2_000; // more than this in one cell is prose in a layout table, not data

    internal sealed record Result(string Markdown, string? Title, bool Truncated, bool LittleText);

    internal static Result Convert(string html, Uri documentUrl, int maxChars, CancellationToken token)
    {
        var parsed = new TreeBuilder(html, token).Build();
        var baseUrl = parsed.BaseHref is { } href && Uri.TryCreate(documentUrl, href, out var declared)
                      && declared.Scheme is "http" or "https" ? declared : documentUrl;
        Measure(parsed.Root);
        var (root, rootIsPage) = SelectRoot(parsed.Root);
        var writer = new MarkdownWriter(maxChars);
        new Walker(baseUrl, writer, token, rootIsPage).Children(root);
        // Fetched text is external data: repair NUL and malformed UTF-16 (for example a
        // lone-surrogate numeric reference) so it is persistable model input.
        var markdown = TextBounds.Repair(writer.ToString());
        return new(markdown, parsed.Title, parsed.Truncated || writer.Truncated,
            LittleText: markdown.Length < 200 && parsed.HasScripts);
    }

    private sealed class Node(string? tag)
    {
        internal readonly string? Tag = tag; // null marks a text node
        internal string? Text;
        internal List<Node>? Children;
        internal List<KeyValuePair<string, string>>? Attributes;
        internal int TextLength;
        internal bool ContainsBlock;

        internal string? Attribute(string name)
        {
            if (Attributes is null) return null;
            foreach (var attribute in Attributes)
                if (attribute.Key == name) return attribute.Value;
            return null;
        }

        internal void Add(Node child) => (Children ??= []).Add(child);
    }

    private sealed record Parsed(Node Root, string? Title, string? BaseHref, bool Truncated, bool HasScripts);

    private static readonly HashSet<string> VoidElements = new(StringComparer.Ordinal)
    { "area", "base", "br", "col", "embed", "hr", "img", "input", "keygen", "link", "meta", "param", "source", "track", "wbr" };
    private static readonly HashSet<string> SkippedRawText = new(StringComparer.Ordinal)
    { "script", "style", "noscript", "iframe", "noembed", "noframes", "xmp", "textarea", "title" };
    private static readonly HashSet<string> ClosesParagraph = new(StringComparer.Ordinal)
    {
        "address", "article", "aside", "blockquote", "center", "details", "dialog", "dir", "div", "dl", "dd", "dt",
        "fieldset", "figcaption", "figure", "footer", "form", "h1", "h2", "h3", "h4", "h5", "h6", "header", "hgroup",
        "hr", "li", "listing", "main", "menu", "nav", "ol", "p", "pre", "section", "summary", "table", "ul"
    };
    private static readonly string[] ScopeBoundaryList =
        ["#document", "html", "table", "td", "th", "caption", "template", "button", "object", "marquee", "applet"];
    private static readonly string[] ListScopeBoundaries = ["ul", "ol", "menu", "dir", .. ScopeBoundaryList];
    private static readonly string[] DefinitionScopeBoundaries = ["dl", .. ScopeBoundaryList];
    // Phrasing-element end tags do not close these; a stray </span> must not end a div.
    private static readonly HashSet<string> Special = new(StringComparer.Ordinal)
    {
        "#document", "address", "article", "aside", "blockquote", "body", "center", "dd", "details", "dialog", "dir",
        "div", "dl", "dt", "fieldset", "figcaption", "figure", "footer", "form", "h1", "h2", "h3", "h4", "h5", "h6",
        "head", "header", "hgroup", "html", "li", "listing", "main", "menu", "nav", "ol", "p", "pre", "section",
        "select", "summary", "table", "tbody", "td", "tfoot", "th", "thead", "tr", "ul"
    };
    private static readonly HashSet<string> BlockContent = new(StringComparer.Ordinal)
    { "table", "pre", "ul", "ol", "dl", "blockquote", "h1", "h2", "h3", "h4", "h5", "h6" };
    private static readonly HashSet<string> KeptAttributes = new(StringComparer.Ordinal)
    { "href", "hreflang", "src", "alt", "class", "id", "role", "hidden", "aria-hidden", "style", "start", "open", "colspan" };
    private static readonly HashSet<string> Headings = new(StringComparer.Ordinal) { "h1", "h2", "h3", "h4", "h5", "h6" };

    private sealed class TreeBuilder(string html, CancellationToken token)
    {
        private readonly Node _root = new("#document");
        // The open-element stack with indexes that answer "where is the topmost <tag>" and
        // "where is the topmost Special entry" in O(1). End tags, and start tags refused or not
        // pushed at the depth cap, are not all charged to the node budget, so no per-tag step
        // may walk the (up to MaxDepth + 1 entry) stack: 4 MiB of such tags against a full
        // stack would be ~1e8-1e9 steps. Every _open mutation goes through Push/PopFrom.
        private readonly List<Node> _open = [];
        private readonly List<int> _sameBelow = [];  // next lower index with the same tag, or -1
        private readonly List<int> _specialAt = [];  // topmost Special index in _open[0..i]
        private readonly Dictionary<string, int> _top = new(StringComparer.Ordinal); // open tags only
        private int _nodes;
        private bool _truncated;
        private bool _hasScripts;
        private string? _title;
        private string? _baseHref;
        private bool _bodySeen;

        private Node Current => _open[^1];

        private void Push(Node element)
        {
            var index = _open.Count;
            var tag = element.Tag!;
            _open.Add(element);
            _sameBelow.Add(_top.TryGetValue(tag, out var below) ? below : -1);
            _top[tag] = index;
            _specialAt.Add(Special.Contains(tag) ? index : _specialAt[^1]); // #document is Special
        }

        // Removes _open[index..]; the removed entries were pushed, so this is amortized O(1).
        private void PopFrom(int index)
        {
            for (var position = _open.Count - 1; position >= index; position--)
            {
                var tag = _open[position].Tag!;
                if (_sameBelow[position] < 0) _top.Remove(tag);
                else _top[tag] = _sameBelow[position];
            }
            var count = _open.Count - index;
            _open.RemoveRange(index, count);
            _sameBelow.RemoveRange(index, count);
            _specialAt.RemoveRange(index, count);
        }

        private int Top(string tag) => _top.TryGetValue(tag, out var index) ? index : -1;

        private bool IsOpen(string tag) => _top.ContainsKey(tag);

        internal Parsed Build()
        {
            Push(_root);
            var index = 0;
            var steps = 0;
            while (index < html.Length && !_truncated)
            {
                if ((++steps & 0x3FF) == 0) token.ThrowIfCancellationRequested();
                var lt = html.IndexOf('<', index);
                if (lt < 0) lt = html.Length;
                if (lt > index)
                {
                    AddText(html[index..lt]);
                    index = lt;
                    continue;
                }

                if (string.CompareOrdinal(html, index, "<!--", 0, 4) == 0)
                {
                    var end = html.IndexOf("-->", index + 2, StringComparison.Ordinal); // "<!-->" is a whole comment
                    index = end < 0 ? html.Length : end + 3;
                }
                else if (index + 1 < html.Length && html[index + 1] is '!' or '?')
                {
                    var end = html.IndexOf('>', index + 2);
                    index = end < 0 ? html.Length : end + 1;
                }
                else if (index + 2 < html.Length && html[index + 1] == '/' && char.IsAsciiLetter(html[index + 2]))
                {
                    var nameEnd = NameEnd(index + 2);
                    var name = html[(index + 2)..nameEnd].ToLowerInvariant();
                    var end = html.IndexOf('>', nameEnd);
                    index = end < 0 ? html.Length : end + 1;
                    EndTag(name);
                }
                else if (index + 1 < html.Length && html[index + 1] == '/')
                {
                    var end = html.IndexOf('>', index + 2); // </> and </3 are bogus comments
                    index = end < 0 ? html.Length : end + 1;
                }
                else if (index + 1 < html.Length && char.IsAsciiLetter(html[index + 1]))
                {
                    index = StartTag(index);
                }
                else
                {
                    AddText("<");
                    index++;
                }
            }
            return new(_root, _title, _baseHref, _truncated, _hasScripts);
        }

        private int NameEnd(int index)
        {
            while (index < html.Length && !char.IsWhiteSpace(html[index]) && html[index] is not ('/' or '>'))
                index++;
            return index;
        }

        private int StartTag(int index)
        {
            var nameEnd = NameEnd(index + 1);
            var name = html[(index + 1)..nameEnd].ToLowerInvariant();
            var position = nameEnd;
            var selfClosing = false;
            List<KeyValuePair<string, string>>? attributes = null;
            while (position < html.Length)
            {
                while (position < html.Length && (char.IsWhiteSpace(html[position]) || html[position] == '/'))
                {
                    if (html[position] == '/' && position + 1 < html.Length && html[position + 1] == '>')
                        selfClosing = true;
                    position++;
                }
                if (position >= html.Length) break;
                if (html[position] == '>') { position++; break; }

                var attributeStart = position++;
                while (position < html.Length && !char.IsWhiteSpace(html[position])
                       && html[position] is not ('/' or '>' or '='))
                    position++;
                var attributeName = html[attributeStart..position];
                while (position < html.Length && char.IsWhiteSpace(html[position])) position++;
                string? value = null;
                if (position < html.Length && html[position] == '=')
                {
                    position++;
                    while (position < html.Length && char.IsWhiteSpace(html[position])) position++;
                    int valueStart, valueEnd;
                    if (position < html.Length && html[position] is '"' or '\'')
                    {
                        var close = html.IndexOf(html[position], position + 1);
                        valueStart = position + 1;
                        valueEnd = close < 0 ? html.Length : close;
                        position = close < 0 ? html.Length : close + 1;
                    }
                    else
                    {
                        valueStart = position;
                        while (position < html.Length && !char.IsWhiteSpace(html[position]) && html[position] != '>')
                            position++;
                        valueEnd = position;
                    }
                    if (valueEnd - valueStart <= MaxAttributeValueLength)
                        value = html[valueStart..valueEnd];
                }
                var key = attributeName.ToLowerInvariant();
                if (KeptAttributes.Contains(key) && (attributes?.Count ?? 0) < 16
                    && (value is not null || key is "hidden" or "open"))
                    (attributes ??= []).Add(new(key, value is null ? "" : WebUtility.HtmlDecode(value)));
            }

            if (name == "script") _hasScripts = true;
            if (name == "plaintext")
            {
                OpenElement(name, attributes, selfClosing: false);
                AddText(html[position..]);
                return html.Length;
            }
            if (SkippedRawText.Contains(name) && !selfClosing)
            {
                var close = FindRawTextEnd(name, position);
                if (name == "title" && _title is null && !IsOpen("svg"))
                {
                    var title = Collapse(WebUtility.HtmlDecode(html[position..close.ContentEnd]));
                    if (title.Length > 0) _title = TextBounds.Repair(TextBounds.Truncate(title, MaxTitleLength));
                }
                return close.Next;
            }
            OpenElement(name, attributes, selfClosing);
            return position;
        }

        private (int ContentEnd, int Next) FindRawTextEnd(string name, int from)
        {
            var search = from;
            while (true)
            {
                var close = html.IndexOf("</" + name, search, StringComparison.OrdinalIgnoreCase);
                if (close < 0) return (html.Length, html.Length);
                var after = close + 2 + name.Length;
                if (after >= html.Length || char.IsWhiteSpace(html[after]) || html[after] is '/' or '>')
                {
                    var end = html.IndexOf('>', after);
                    return (close, end < 0 ? html.Length : end + 1);
                }
                search = close + 1;
            }
        }

        private void OpenElement(string name, List<KeyValuePair<string, string>>? attributes, bool selfClosing)
        {
            switch (name)
            {
                case "html":
                    return;
                case "head":
                    if (_bodySeen || IsOpen("head")) return;
                    break;
                case "body":
                    CloseHead();
                    if (_bodySeen) return;
                    _bodySeen = true;
                    break;
                case "base":
                    if (_baseHref is null && attributes?.FirstOrDefault(item => item.Key == "href").Value is { Length: > 0 } href)
                        _baseHref = href;
                    return;
                case "meta" or "link":
                    return;
                default:
                    if (Current.Tag == "head") CloseHead();
                    break;
            }

            if (ClosesParagraph.Contains(name)) CloseNearest(["p"], ScopeBoundaryList);
            switch (name)
            {
                case "li":
                    CloseNearest(["li"], ListScopeBoundaries);
                    break;
                case "dt" or "dd":
                    CloseNearest(["dt", "dd"], DefinitionScopeBoundaries);
                    break;
                case "tr":
                    CloseNearest(["tr"], ["table", "thead", "tbody", "tfoot"]);
                    break;
                case "td" or "th":
                    CloseNearest(["td", "th"], ["tr", "table"]);
                    break;
                case "thead" or "tbody" or "tfoot":
                    CloseNearest(["thead", "tbody", "tfoot"], ["table"]);
                    break;
                case "option":
                    CloseNearest(["option"], ["select", "datalist", "optgroup"]);
                    break;
                case "optgroup":
                    CloseNearest(["option", "optgroup"], ["select"]);
                    break;
                case "a":
                    CloseNearest(["a"], ScopeBoundaryList);
                    break;
                default:
                    if (Headings.Contains(name) && Headings.Contains(Current.Tag!)) PopFrom(_open.Count - 1);
                    break;
            }

            if (!Count()) return;
            var element = new Node(name) { Attributes = attributes };
            Current.Add(element);
            if (!selfClosing && !VoidElements.Contains(name) && _open.Count <= MaxDepth)
                Push(element);
        }

        private void CloseHead()
        {
            var head = Top("head");
            if (head > 0) PopFrom(head);
        }

        private void EndTag(string name)
        {
            if (name == "br")
            {
                OpenElement("br", null, selfClosing: true);
                return;
            }
            if (name is "html" or "body") return; // content after </body> is still page content
            // Closes the topmost open <name> unless (for a phrasing name) a Special element is
            // open above it: the result of walking down from the top until the first entry
            // named name, or a Special entry.
            var index = Top(name);
            if (index <= 0) return;
            if (!Special.Contains(name) && _specialAt[^1] > index) return;
            PopFrom(index);
        }

        // Closes the topmost open target unless a boundary is open above it: the result of
        // walking down from the top until the first target or boundary (the sets are disjoint;
        // #document, a boundary at index 0, is never above a target).
        private void CloseNearest(string[] targets, string[] boundaries)
        {
            var target = -1;
            foreach (var tag in targets) target = Math.Max(target, Top(tag));
            if (target <= 0) return;
            foreach (var tag in boundaries)
                if (Top(tag) > target) return;
            PopFrom(target);
        }

        private void AddText(string raw)
        {
            if (Current.Tag == "head")
            {
                if (string.IsNullOrWhiteSpace(raw)) return;
                CloseHead();
            }
            if (!Count()) return;
            Current.Add(new Node(null) { Text = raw.Contains('&') ? WebUtility.HtmlDecode(raw) : raw });
        }

        private bool Count()
        {
            if (++_nodes <= MaxNodes) return true;
            _truncated = true;
            return false;
        }
    }

    // One post-order pass: visible text length (for main-content selection) and whether
    // a subtree holds block structure (for layout-table detection). Recursion depth is
    // bounded by the builder's depth cap.
    private static void Measure(Node node)
    {
        if (node.Tag is null)
        {
            foreach (var character in node.Text!)
                if (!char.IsWhiteSpace(character)) node.TextLength++;
            return;
        }
        if (node.Children is null) return;
        foreach (var child in node.Children)
        {
            Measure(child);
            node.TextLength += child.TextLength;
            node.ContainsBlock |= child.ContainsBlock || child.Tag is { } tag && BlockContent.Contains(tag);
        }
    }

    // Prefer the page's main region, then a dominant article; otherwise the body with
    // page chrome (header/footer/banner outside content sections) removed by the walker.
    private static (Node Root, bool RootIsPage) SelectRoot(Node document)
    {
        Node? main = null, article = null, body = null;
        Find(document);
        if (main is { TextLength: > 0 }) return (main, false);
        var page = body ?? document;
        if (article is not null && article.TextLength * 2 >= page.TextLength) return (article, false);
        return (page, true);

        void Find(Node node)
        {
            if (node.Children is null) return;
            foreach (var child in node.Children)
            {
                if (child.Tag is null || Hidden(child)) continue;
                if ((child.Tag == "main" || child.Attribute("role") == "main") && child.TextLength > (main?.TextLength ?? -1))
                    main = child;
                if (child.Tag == "article" && child.TextLength > (article?.TextLength ?? -1)) article = child;
                if (child.Tag == "body") body ??= child;
                Find(child);
            }
        }
    }

    private static bool Hidden(Node node)
    {
        if (node.Attribute("hidden") is not null || node.Attribute("aria-hidden") == "true") return true;
        var style = node.Attribute("style");
        return style is not null && (style.Replace(" ", "", StringComparison.Ordinal).Contains("display:none", StringComparison.OrdinalIgnoreCase)
                                     || style.Replace(" ", "", StringComparison.Ordinal).Contains("visibility:hidden", StringComparison.OrdinalIgnoreCase));
    }

    private static string Collapse(string text)
    {
        var builder = new StringBuilder(text.Length);
        var space = false;
        foreach (var character in text)
        {
            if (char.IsWhiteSpace(character)) { space = builder.Length > 0; continue; }
            if (space) builder.Append(' ');
            space = false;
            builder.Append(character);
        }
        return builder.ToString();
    }

    private sealed class Walker(Uri baseUrl, MarkdownWriter writer, CancellationToken token, bool rootIsPage)
    {
        private static readonly HashSet<string> Skipped = new(StringComparer.Ordinal)
        {
            "head", "nav", "aside", "template", "svg", "canvas", "object", "embed", "video", "audio", "map", "area",
            "input", "select", "option", "optgroup", "button", "datalist", "dialog", "menu", "source", "track"
        };
        private static readonly HashSet<string> SkippedRoles = new(StringComparer.Ordinal)
        { "navigation", "search", "complementary", "menu", "menubar", "toolbar", "tablist", "dialog", "alertdialog" };
        private static readonly HashSet<string> NoiseClasses = new(StringComparer.OrdinalIgnoreCase)
        {
            "sidebar", "breadcrumb", "breadcrumbs", "cookie", "cookies", "cookie-banner", "advert", "advertisement",
            "ads", "share", "social", "newsletter", "skip-link", "skiplink", "visually-hidden", "sr-only",
            "screen-reader-text", "toc"
        };
        private static readonly HashSet<string> Blocks = new(StringComparer.Ordinal)
        {
            "p", "div", "section", "article", "main", "header", "footer", "address", "figure", "figcaption", "center",
            "fieldset", "legend", "form", "details", "hgroup", "body", "caption", "search"
        };
        private static readonly string[] NamingAttributes = ["class", "id"];
        private int _content; // article/main/section ancestors: chrome inside them is content
        private int _steps;

        internal void Children(Node node)
        {
            if (node.Children is null) return;
            foreach (var child in node.Children)
            {
                if (writer.Full) return;
                Visit(child);
            }
        }

        private void Visit(Node node)
        {
            if ((++_steps & 0x3FF) == 0) token.ThrowIfCancellationRequested();
            if (node.Tag is not { } tag)
            {
                writer.Text(node.Text!);
                return;
            }
            if (Skip(node, tag)) return;

            switch (tag)
            {
                case "h1" or "h2" or "h3" or "h4" or "h5" or "h6":
                    writer.Block();
                    if (writer.InlineOnly == 0 && node.TextLength > 0)
                    {
                        writer.Token(new string('#', tag[1] - '0') + " ");
                        writer.SuppressSpace();
                    }
                    writer.InlineOnly++;
                    Children(node);
                    writer.InlineOnly--;
                    writer.Block();
                    return;
                case "br":
                    writer.LineBreak();
                    return;
                case "hr":
                    writer.Block();
                    if (writer.InlineOnly == 0) writer.Token("---");
                    writer.Block();
                    return;
                case "pre" or "listing" or "plaintext":
                    Preformatted(node);
                    return;
                case "code" or "kbd" or "samp" or "tt":
                    writer.InlineCode(Collapse(GatherText(node)));
                    return;
                case "a":
                    Link(node);
                    return;
                case "img":
                    Image(node);
                    return;
                case "strong" or "b":
                    Emphasis(node, "**");
                    return;
                case "em" or "i" or "cite" or "dfn":
                    Emphasis(node, "*");
                    return;
                case "del" or "s" or "strike":
                    Emphasis(node, "~~");
                    return;
                case "ul" or "ol" or "dir":
                    List(node, tag == "ol");
                    return;
                case "li":
                    Item(node, "- ");
                    return;
                case "dl":
                    writer.Block();
                    Children(node);
                    writer.Block();
                    return;
                case "dt" or "summary":
                    writer.LineBreak();
                    Emphasis(node, "**");
                    writer.LineBreak();
                    return;
                case "dd":
                    writer.LineBreak();
                    writer.PushPrefix("  ", "  ", isList: true);
                    Children(node);
                    writer.PopPrefix();
                    writer.LineBreak();
                    return;
                case "blockquote":
                    writer.Block();
                    writer.PushPrefix("> ", "> ", isList: false);
                    Children(node);
                    writer.PopPrefix();
                    writer.Block();
                    return;
                case "table":
                    Table(node);
                    return;
                case "tr":
                    writer.LineBreak();
                    Children(node);
                    writer.LineBreak();
                    return;
                case "td" or "th":
                    writer.Text(" ");
                    Children(node);
                    writer.Text(" ");
                    return;
                case "q":
                    writer.Token("\"");
                    Children(node);
                    writer.Attach("\"");
                    return;
            }

            var block = Blocks.Contains(tag);
            var content = tag is "article" or "main" or "section";
            if (block) writer.Block();
            if (content) _content++;
            Children(node);
            if (content) _content--;
            if (block) writer.Block();
        }

        private bool Skip(Node node, string tag)
        {
            if (Skipped.Contains(tag) || Hidden(node)) return true;
            if (node.Attribute("role") is { } role
                && (SkippedRoles.Contains(role) || rootIsPage && _content == 0 && role is "banner" or "contentinfo"))
                return true;
            if (rootIsPage && _content == 0 && tag is "header" or "footer") return true;
            foreach (var attribute in NamingAttributes)
            {
                if (node.Attribute(attribute) is not { Length: > 0 } names) continue;
                foreach (var name in names.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                    if (NoiseClasses.Contains(name)) return true;
            }
            return false;
        }

        private void Emphasis(Node node, string marker)
        {
            if (node.TextLength == 0)
            {
                Children(node);
                return;
            }
            var frame = writer.OpenEmphasis(marker);
            Children(node);
            writer.CloseEmphasis(frame);
        }

        private void Link(Node node)
        {
            var target = Resolve(node.Attribute("href"), allowMail: true);
            if (target is null || node.TextLength == 0 && !HasImage(node))
            {
                Children(node);
                return;
            }
            writer.Token("[");
            writer.SuppressSpace();
            writer.InlineOnly++;
            Children(node);
            writer.InlineOnly--;
            writer.Attach("](" + target + ")");
        }

        private void Image(Node node)
        {
            var alt = Collapse(node.Attribute("alt") ?? "");
            var source = Resolve(node.Attribute("src"), allowMail: false);
            if (alt.Length == 0 || source is null) return;
            writer.Token("![" + alt.Replace("[", "\\[", StringComparison.Ordinal).Replace("]", "\\]", StringComparison.Ordinal)
                         + "](" + source + ")");
        }

        private static bool HasImage(Node node)
        {
            if (node.Children is null) return false;
            foreach (var child in node.Children)
                if (child.Tag == "img" && child.Attribute("alt") is { Length: > 0 } || child.Tag is not null && HasImage(child))
                    return true;
            return false;
        }

        private string? Resolve(string? reference, bool allowMail)
        {
            if (string.IsNullOrWhiteSpace(reference)) return null;
            reference = reference.Trim();
            if (reference.StartsWith('#')) return null; // same-document anchors are page chrome
            if (!Uri.TryCreate(baseUrl, reference, out var target)) return null;
            if (target.Scheme is not ("http" or "https") && !(allowMail && target.Scheme == "mailto")) return null;
            var text = target.AbsoluteUri;
            if (text.Length > WebFetchTool.MaximumUrlLength) return null;
            return text.Replace("(", "%28", StringComparison.Ordinal).Replace(")", "%29", StringComparison.Ordinal);
        }

        // The language switcher of a page that puts it in its content without navigation markup: a list whose items are each
        // only a link to another language (hreflang, every one different). Its length, or 0 for any other list.
        private static int LanguageVersions(Node list)
        {
            if (list.Children is null) return 0;
            var languages = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in list.Children)
            {
                if (item.Tag is null && string.IsNullOrWhiteSpace(item.Text)) continue;
                if (item.Tag != "li") return 0;
                var link = item;
                while (link is { Tag: not "a" }) link = link.Children?.FirstOrDefault(child => child.Tag is not null);
                if (link?.Attribute("hreflang") is not { Length: > 0 } language || link.TextLength != item.TextLength
                    || !languages.Add(language)) return 0;
            }
            return languages.Count >= MinLanguageVersions ? languages.Count : 0;
        }

        private void List(Node node, bool ordered)
        {
            writer.Block();
            if (LanguageVersions(node) is > 0 and var versions)
            {
                writer.Text($"({versions} links to other language versions left out)");
                writer.Block();
                return;
            }
            var number = ordered && int.TryParse(node.Attribute("start"), out var start) && start is >= 0 and < 1_000_000
                ? start : 1;
            if (node.Children is not null)
            {
                foreach (var child in node.Children)
                {
                    if (writer.Full) return;
                    if (child.Tag == "li" && !Skip(child, "li"))
                        Item(child, ordered ? $"{number++}. " : "- ");
                    else
                        Visit(child);
                }
            }
            writer.Block();
        }

        private void Item(Node node, string marker)
        {
            writer.LineBreak();
            writer.PushPrefix(marker, new string(' ', marker.Length), isList: true);
            Children(node);
            writer.PopPrefix();
            writer.LineBreak();
        }

        private void Preformatted(Node node)
        {
            var text = new StringBuilder();
            Gather(node, text, preserveBreaks: true);
            var code = text.ToString().Replace("\r\n", "\n", StringComparison.Ordinal);
            if (code.StartsWith('\n')) code = code[1..]; // HTML ignores a newline right after <pre>
            writer.CodeBlock(Language(node), code.TrimEnd());
        }

        private static string? Language(Node pre)
        {
            var classes = pre.Attribute("class");
            if (classes is null && pre.Children?.FirstOrDefault(child => child.Tag == "code") is { } code)
                classes = code.Attribute("class");
            if (classes is null) return null;
            foreach (var name in classes.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                foreach (var prefix in new[] { "language-", "lang-", "highlight-source-", "highlight-" })
                {
                    if (!name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
                    var language = name[prefix.Length..];
                    if (language.Length is > 0 and <= 32
                        && language.All(character => char.IsAsciiLetterOrDigit(character) || character is '+' or '#' or '_' or '.' or '-'))
                        return language.ToLowerInvariant();
                }
            }
            return null;
        }

        private static string GatherText(Node node)
        {
            var text = new StringBuilder();
            Gather(node, text, preserveBreaks: false);
            return text.ToString();
        }

        private static void Gather(Node node, StringBuilder text, bool preserveBreaks)
        {
            if (node.Tag is null)
            {
                text.Append(node.Text);
                return;
            }
            if (node.Tag == "br") text.Append(preserveBreaks ? '\n' : ' ');
            if (node.Children is null) return;
            foreach (var child in node.Children) Gather(child, text, preserveBreaks);
        }

        private void Table(Node table)
        {
            var rows = new List<Node>();
            Node? caption = null;
            foreach (var child in table.Children ?? [])
            {
                if (child.Tag is not { } tag || Skip(child, tag)) continue;
                if (tag == "tr") rows.Add(child);
                else if (tag is "thead" or "tbody" or "tfoot")
                    rows.AddRange(child.Children?.Where(row => row.Tag == "tr" && !Skip(row, "tr")) ?? []);
                else if (tag == "caption") caption = child;
            }
            var cells = rows.Select(row => row.Children?.Where(cell => cell.Tag is "td" or "th" && !Skip(cell, cell.Tag)).ToList() ?? []).ToList();
            var columns = cells.Count == 0 ? 0 : cells.Max(row => row.Count);
            var layout = columns is < 2 or > MaxTableColumns
                || cells.Any(row => row.Any(cell => cell.ContainsBlock || cell.TextLength > MaxCellText));
            if (layout || writer.InlineOnly > 0)
            {
                // Layout tables (and tables inside link text or cells) read as their content.
                writer.Block();
                Children(table);
                writer.Block();
                return;
            }

            writer.Block();
            if (caption is not null)
            {
                writer.InlineOnly++;
                Children(caption);
                writer.InlineOnly--;
                writer.Block();
            }
            var first = true;
            foreach (var row in cells)
            {
                if (writer.Full) return;
                if (row.Count == 0) continue;
                var line = new StringBuilder("|");
                for (var column = 0; column < columns && line.Length <= writer.Room; column++)
                    line.Append(' ').Append(column < row.Count ? Cell(row[column]) : "").Append(" |");
                writer.Line(line.ToString());
                if (first)
                {
                    writer.Line("|" + string.Concat(Enumerable.Repeat(" --- |", columns)));
                    first = false;
                }
            }
            writer.Block();
        }

        private string Cell(Node cell)
        {
            // A cell cut at the room left makes its row overflow it, so the cut is reported like any other.
            var cellWriter = new MarkdownWriter(writer.Room) { InlineOnly = 1 };
            new Walker(baseUrl, cellWriter, token, rootIsPage: false).Children(cell);
            return cellWriter.ToString().Trim().Replace("|", "\\|", StringComparison.Ordinal);
        }
    }

    private sealed class MarkdownWriter(int maxChars)
    {
        private readonly StringBuilder _out = new();
        private readonly List<Prefix> _prefixes = [];
        private readonly List<EmphasisFrame> _emphasis = [];
        private int _pendingBreak; // 0 none, 1 line break, 2 blank line
        private bool _pendingSpace;
        private bool _suppressSpace;
        private bool _atLineStart = true;
        internal int InlineOnly; // > 0: link text, headings, cells; block breaks become spaces

        internal bool Truncated { get; private set; }
        internal bool Full => Truncated;
        internal int Room => Math.Max(0, maxChars - _out.Length);

        internal sealed class EmphasisFrame(string marker)
        {
            internal readonly string Marker = marker;
            internal bool Opened;
        }

        private sealed class Prefix(string first, string rest, bool isList)
        {
            internal readonly string First = first;
            internal readonly string Rest = rest;
            internal readonly bool IsList = isList;
            internal bool Used;
        }

        internal void Block()
        {
            if (InlineOnly > 0) { _pendingSpace = true; return; }
            _pendingBreak = Math.Max(_pendingBreak, _prefixes.Count > 0 && _prefixes[^1].IsList ? 1 : 2);
        }

        internal void LineBreak()
        {
            if (InlineOnly > 0) { _pendingSpace = true; return; }
            _pendingBreak = Math.Max(_pendingBreak, 1);
        }

        internal void PushPrefix(string first, string rest, bool isList) => _prefixes.Add(new(first, rest, isList));
        internal void PopPrefix() => _prefixes.RemoveAt(_prefixes.Count - 1);
        internal void SuppressSpace() => _suppressSpace = true;

        internal void Text(string text)
        {
            foreach (var character in text)
            {
                if (char.IsWhiteSpace(character))
                {
                    _pendingSpace = true;
                    continue;
                }
                Flush();
                Append(character);
                if (Truncated) return;
            }
        }

        // An atomic run of visible text: markdown syntax or already-formatted inline code.
        internal void Token(string token)
        {
            Flush();
            Append(token);
        }

        // Closing syntax attaches to the preceding text; pending whitespace stays after it.
        internal void Attach(string token)
        {
            if (_out.Length == 0) return;
            Append(token);
        }

        internal EmphasisFrame OpenEmphasis(string marker)
        {
            var frame = new EmphasisFrame(marker);
            _emphasis.Add(frame);
            return frame;
        }

        internal void CloseEmphasis(EmphasisFrame frame)
        {
            _emphasis.Remove(frame);
            if (frame.Opened) Append(frame.Marker);
        }

        internal void InlineCode(string code)
        {
            if (code.Length == 0) return;
            var longest = 0;
            var run = 0;
            foreach (var character in code)
            {
                run = character == '`' ? run + 1 : 0;
                longest = Math.Max(longest, run);
            }
            var fence = new string('`', longest + 1);
            var pad = code[0] == '`' || code[^1] == '`' ? " " : "";
            Token(fence + pad + code + pad + fence);
        }

        internal void CodeBlock(string? language, string code)
        {
            if (code.Length == 0) return;
            if (InlineOnly > 0)
            {
                InlineCode(Collapse(code));
                return;
            }
            var longest = 0;
            var run = 0;
            foreach (var character in code)
            {
                run = character == '`' ? run + 1 : 0;
                longest = Math.Max(longest, run);
            }
            var fence = new string('`', Math.Max(3, longest + 1));
            Block();
            Line(fence + language);
            foreach (var line in code.Split('\n'))
            {
                if (Truncated) return;
                Line(line, allowEmpty: true);
            }
            Line(fence);
            Block();
        }

        // A complete line at the current prefix (table rows, fences, code lines).
        internal void Line(string text, bool allowEmpty = false)
        {
            if (text.Length == 0 && !allowEmpty) return;
            LineBreak();
            Flush(forceLine: true);
            Append(text.TrimEnd());
            _pendingBreak = Math.Max(_pendingBreak, 1);
        }

        private void Flush(bool forceLine = false)
        {
            if (_out.Length == 0 && !forceLine)
            {
                _pendingBreak = 0;
                _pendingSpace = false;
            }
            if (_pendingBreak > 0)
            {
                if (_out.Length > 0)
                {
                    // Markdown emphasis cannot span blocks: close here, reopen at the next text.
                    for (var index = _emphasis.Count - 1; index >= 0; index--)
                    {
                        if (!_emphasis[index].Opened) continue;
                        Append(_emphasis[index].Marker);
                        _emphasis[index].Opened = false;
                    }
                    TrimTrailingSpaces();
                    _out.Append('\n');
                    if (_pendingBreak == 2) _out.Append(BlankPrefix()).Append('\n');
                }
                _atLineStart = true;
                _pendingBreak = 0;
                _pendingSpace = false;
            }
            if (_atLineStart)
            {
                foreach (var prefix in _prefixes)
                {
                    _out.Append(prefix.Used ? prefix.Rest : prefix.First);
                    prefix.Used = true;
                }
                _atLineStart = false;
                _pendingSpace = false;
            }
            else if (_pendingSpace && !_suppressSpace)
            {
                _out.Append(' ');
            }
            _pendingSpace = false;
            _suppressSpace = false;
            foreach (var frame in _emphasis)
            {
                if (frame.Opened) continue;
                _out.Append(frame.Marker);
                frame.Opened = true;
            }
        }

        // A separator line belongs to the enclosing blocks that already began, not to a
        // quote or list item that starts after it.
        private string BlankPrefix()
        {
            var builder = new StringBuilder();
            foreach (var prefix in _prefixes)
            {
                if (!prefix.Used) break;
                builder.Append(prefix.Rest);
            }
            return builder.ToString().TrimEnd();
        }

        private void TrimTrailingSpaces()
        {
            var end = _out.Length;
            while (end > 0 && _out[end - 1] == ' ') end--;
            _out.Length = end;
        }

        private void Append(char character)
        {
            if (Truncated) return;
            _out.Append(character);
            if (_out.Length > maxChars) Truncated = true;
        }

        private void Append(string text)
        {
            if (Truncated) return;
            _out.Append(text);
            if (_out.Length > maxChars) Truncated = true;
        }

        public override string ToString()
        {
            var text = _out.ToString().TrimEnd();
            return TextBounds.Truncate(text, maxChars);
        }
    }
}
