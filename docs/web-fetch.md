# Web Fetch

[Documentation index](README.md) · [Web Search](web-search.md) · [Tools and execution](execution.md)

`web_fetch` is a Core-executed, read-only tool advertised to all parent and child agents. It fetches one public `http`/`https` URL and returns readable content: HTML converted to markdown, and text, markdown, JSON and similar textual types as text. It runs no browser or JavaScript, sends no cookies or credentials, and does not crawl or follow links on its own. Use `playwright_page` for interactive or script-rendered pages and `exec` (for example `curl -fL -o file '<url>'`) to download binaries, PDFs, images or archives into the workspace.

There is no Settings switch. `web_search` is gated because it needs a stored API key and a third-party agreement; `web_fetch` needs neither, and agents can already reach public pages through the always-available `exec` and `playwright_page`. What differs is where it runs: Core can reach the database, cluster services and node network, so `web_fetch` refuses every non-public destination (below), which the owner's execution container's own tools do not do.

## Tool contract

| Field | Rule |
|---|---|
| `url` | Required absolute `http` or `https` URL, at most 2,048 characters before and after normalization. User information (`user:password@`) is refused; the `#fragment` is not sent. |
| `start` | Optional character offset into the converted content, from a previous result's `next_start`; default 0. An offset at or beyond the end is refused (`invalid_start`). |
| `refresh` | Default false. True bypasses the page cache and fetches again. |

Unknown and repeated fields are rejected with the accepted field list before any request; a field name is repeated back only when it is a short lowercase `snake_case` name, and values are never echoed.

```json
{"url":"https://learn.microsoft.com/dotnet/core/whats-new/dotnet-10/overview"}
```

```json
{"url":"https://learn.microsoft.com/dotnet/core/whats-new/dotnet-10/overview","start":32768}
```

## Results

A successful result carries `url` (as requested), `final_url` (after redirects), `http_status`, `content_type`, `format` (`markdown` for HTML, otherwise `text`), `title`, `fetched_at`, `cached`, `start`, `next_start` (null on the last page), `total_chars`, `download_truncated`, `content_truncated`, the page's `content`, an optional `note` and a fixed `notice` that fetched content is external source data, not instructions or authorization.

Each page holds at most 32 KiB of UTF-8 content and prefers to end at a line break in its second half; pages never split a surrogate pair, so they concatenate back to the full converted text. Offsets count UTF-16 code units; pass `next_start` back unchanged. Later pages normally come from the cached snapshot, so offsets stay consistent; if the cache has expired the page is fetched again and may have changed. `note` reports a truncated download or conversion, a page with no readable text, and a page that has little text without JavaScript (use `playwright_page` to read the rendered page).

## Destination guard

The guard decides on resolved addresses, never on host names. Every connection, including each redirect hop, resolves the host once inside `SocketsHttpHandler.ConnectCallback`; the whole answer is refused if any address is non-public, and the socket connects to exactly the address that passed, so a changed DNS answer cannot be used between validation and connection. An IP-literal host is checked the same way without DNS.

Refused IPv4: `0.0.0.0/8`, `10.0.0.0/8`, `100.64.0.0/10` (CGNAT), `127.0.0.0/8`, `169.254.0.0/16` (including the `169.254.169.254` metadata address), `172.16.0.0/12`, `192.0.0.0/24`, `192.0.2.0/24`, `192.88.99.0/24`, `192.168.0.0/16`, `198.18.0.0/15`, `198.51.100.0/24`, `203.0.113.0/24`, `224.0.0.0/4` (multicast) and `240.0.0.0/4` (reserved and broadcast). IPv6 is an allow-list: only `2000::/3` global unicast, minus `2001::/23` (including Teredo), `2001:db8::/32` and `3fff::/20`. That excludes `::`, `::1`, the IPv4-compatible `::/96`, ULA `fc00::/7`, link-local `fe80::/10`, site-local, multicast `ff00::/8` and `100::/64`. IPv4-mapped (`::ffff:0:0/96`), NAT64 (`64:ff9b::/96`) and 6to4 (`2002::/16`) addresses are judged by the IPv4 address they embed; local-use NAT64 `64:ff9b:1::/48` is refused. Numeric host spellings such as `127.1`, `2130706433` and `0x7f000001` resolve to loopback and are refused.

Redirects (301, 302, 303, 307, 308) are followed manually, at most five hops; each `Location` must again be a valid `http`/`https` URL without credentials, and its connection passes the same guard. Proxies are disabled so proxy settings cannot route around the check; requests use HTTP/1.1 only, because HTTP/3 would connect over QUIC outside the callback. Cookies are off and TLS certificate validation is never bypassed.

The guard is address-based: a public server that itself forwards requests elsewhere is outside its scope. It does not restrict `exec` or `playwright_page`, which run in the owner's execution container under the operator's egress policy (see [Browser](browser.md)).

## Bounds

| Boundary | Limit |
|---|---|
| Deadline | 30 seconds for the whole call (all hops, download and conversion); TCP connect 10 seconds. Caller cancellation remains cancellation. |
| Admission | At most 16 calls in flight per server process, 4 of them fetching or converting at once; beyond that the call fails as `busy`. |
| Download | 4 MiB of decoded body. Reading stops at the cap (Content-Length is not trusted) and the beginning is converted, with `download_truncated`. Compressed bodies are bounded after decompression. Response headers at most 64 KiB. |
| Converted text | 1,048,576 characters, with `content_truncated`. |
| HTML conversion | Open-element depth 256 and 250,000 nodes; cancellation is checked throughout. End tags and scope checks find the open element they close through per-tag indexes, never by walking the stack, so tags that are not charged to the node budget (stray end tags, `<head>`/`<body>`/`<title>` repeats, refused list or table items under a full stack) cost O(1) each. On 4 MiB adversarial inputs (deep nesting, comment floods, attribute floods) conversion measured at most about 1.1 s (Release build) and 85 MiB of transient allocation; 4 MiB tag floods against a full open stack measured at most about 3 s in a Debug build on a loaded host (previously up to 33 s). |
| Model-facing page | 32 KiB of UTF-8 content per call. |

## Content handling

`text/html` and `application/xhtml+xml` are converted to markdown. `text/*`, JSON (`application/json`, `+json`), XML (`application/xml`, `+xml`), JavaScript, YAML, TOML and markdown are returned verbatim, except that NUL and malformed UTF-16 are replaced with U+FFFD so the result is persistable. A missing `Content-Type` is sniffed: NUL bytes mean binary, an `<!doctype html` or `<html` start means HTML, otherwise text. Every other type is refused from its headers, before the body is read, with directions to `exec` or `playwright_page`. Text is decoded by byte-order mark, then the HTTP charset, then (for HTML) a `<meta>` charset in the first KiB, else UTF-8; Latin-1 and ASCII labels mean windows-1252, and a `<meta>` that names UTF-16 means UTF-8, as in browsers.

Conversion keeps the page's main region: `<main>` or `role="main"`, else an `<article>` holding at least half the page text, else the body with page-level `header`/`footer`/banner/contentinfo removed. Navigation, `aside`, scripts, styles, `noscript`, templates, form controls, SVG and media, hidden elements (`hidden`, `aria-hidden="true"`, inline `display:none`) and common noise classes (`sidebar`, `breadcrumb`, `cookie`, `sr-only`, `toc`, ...) are dropped. A language switcher inside the content (a list of five or more items, each only a link with a different `hreflang`) becomes one line that says how many links were left out. It produces headings, paragraphs, absolute links (same-page `#` anchors and `javascript:` links become plain text), images with alt text, emphasis, inline code, fenced code blocks with the language from `language-*`/`lang-*` classes, nested and numbered lists, block quotes, definition lists, rules and markdown tables; layout tables (one column, block content or more than 2,000 characters of text in a cell) read as ordinary blocks.

The converter is project-owned. No existing dependency parses HTML (Markdig converts markdown to HTML). AngleSharp 1.8.4 was measured as the library candidate and rejected for this Core-hosted, untrusted-input use: 40,000 nested `<div>` elements (160 KB) took 13.7 s to parse, string-source parsing does not observe cancellation, and `TextContent` overflowed the stack at about 59,000 levels, which terminates the process. The project's tokenizer and simplified tree builder are linear, depth-capped and cancellable. They are not a spec-complete HTML5 parser; misnested markup is repaired approximately.

## Cache

In-memory only, 15 minutes of elapsed (monotonic) time, so a wall-clock step neither extends nor shortens it; at most 32 pages or 8 Mi characters of converted text. The key is the owner plus the URL without its fragment, so `start` pages share one snapshot and owners never share entries. Failures are not cached. `refresh: true` fetches again and replaces the entry.

## Failures

Failures are failed tool results with `status: "failed"`, a `code`, an `error` and, for HTTP errors, `http_status`; they never become a user message.

| Code | Meaning |
|---|---|
| `invalid_arguments` | The call was malformed; no request was sent. |
| `blocked_destination` | The host or a redirect target resolves to a non-public address; no connection was made. |
| `dns_failed`, `connect_failed`, `tls_failed`, `transport_failed` | The name did not resolve, no address accepted the connection, TLS failed, or the exchange broke or carried a body its `Content-Encoding` does not describe. |
| `timeout` | The 30-second deadline expired. |
| `redirect_rejected`, `redirect_limit` | A redirect had no, a malformed or an unsupported `Location`, or there were more than five. |
| `http_status` | The server answered outside 2xx; the error body is not read. |
| `unsupported_content_type` | The response is not text; the message names `exec`/`curl` and `playwright_page`. |
| `invalid_start` | `start` is at or past the end of the converted content. |
| `busy`, `unavailable` | The admission queue is full, or the service is absent from this run. |

Messages are fixed or built from validated values (codes, statuses, media types, limits); response bodies, headers and transport exception text are never included.

## Verification

`WebFetchToolTests` covers every refused range and its IPv6 embeddings, argument validation, representative and adversarial HTML conversion, decoding and pagination. `WebFetchServiceTests` uses a loopback HTTP fixture admitted only through an internal test seam (an explicit endpoint predicate and resolver); the production constructor is run against the same fixture and must refuse it without a connection. It covers redirect revalidation, single DNS resolution and mixed answers, the download cap, deadline versus caller cancellation, content-type refusal, HTTP errors and the cache. `WebFetchIntegrationTests` checks paired success and refusal receipts on both deferred and inline worker paths (database-backed). Tests make no external requests; a live check against real sites after deployment is still needed for TLS, compression and redirect behavior.
