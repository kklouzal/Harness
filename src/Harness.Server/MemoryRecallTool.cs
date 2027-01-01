using System.Diagnostics;
using Npgsql;

/// <summary>
/// memory_search and memory_get for one run (docs/memory.md): what is found where, in which order it is given, and what a
/// result says about its source. Storage details, scores and internal states stay out of it.
/// </summary>
internal sealed class MemoryRecallTool(Guid owner, Guid agent, Guid conversation, MemoryWikiStore? wiki, MemoryEditQueue? edits,
    MemoryStore? messages, ILogger? logger)
{
    private const int NeighbourCount = 2;
    private const int MaximumTitle = 100;
    private const int WaitingShown = 2;
    private const int WaitingRead = 20;
    private const int WaitingLength = 300;
    // How a waiting change is about the query: it has half of its words.
    private const double WaitingShare = 0.5;
    // The reranker's whole time: without an answer by then the list is the one the search made.
    internal static readonly TimeSpan RerankBudget = TimeSpan.FromSeconds(1);

    // A question about something said a moment ago finds nothing else: that is no proof that nothing was said.
    internal const string InContextNote = "No message outside your context was found; those still in it are not listed.";

    internal const string WaitingNote = "requested_changes were asked for and are not applied yet: they overrule what the memories above say.";

    private sealed record Found(double? Score, MemoryRecallSearch.PageHit? Page = null, MemoryStore.MemorySearchResult? Message = null);

    internal async Task<string> SearchAsync(MemoryTools.MemorySearchArguments arguments, Guid runId, MessagesInContext? inContext,
        CancellationToken cancellationToken)
    {
        if (wiki is null) throw new InvalidOperationException("Memory tools are unavailable for this run.");
        var words = RecallWords.Parse(arguments.Query);
        // One query embedding serves the Wiki passages and the messages. Without it both are searched by words.
        MemoryStore.QueryEmbedding? embedding = null;
        ConversationRecallUnavailableException? unavailable = null;
        if (messages is not null)
        {
            try
            {
                embedding = await messages.EmbedQueryAsync(owner, arguments.Query, MemoryTools.SearchEmbeddingBudget, cancellationToken);
            }
            catch (ConversationRecallUnavailableException exception)
            {
                unavailable = exception;
                if (logger?.IsEnabled(LogLevel.Information) == true)
                    logger.LogInformation(exception.InnerException, "memory_search of run {RunId} goes by words: the query could not be embedded", runId);
            }
        }
        var (searchWords, literal) = ActiveMemoryText.SearchWords(arguments.Query);
        var saved = await wiki.Recall.SearchAsync(owner, agent, searchWords, embedding,
            new(Transcripts: false, ExcludeConversation: null, ExplicitRemembers: true, WholePageFallback: true, literal, words.NamesQuery),
            MemoryRecallSearch.ListSize, cancellationToken);
        var texts = new HashSet<string>(StringComparer.Ordinal);
        var pages = MemoryRecallSearch.ToolResults(saved.Candidates, arguments.Limit, words, texts);
        if (pages.Count == 0 && messages is null) throw new InvalidOperationException("Memory tools are unavailable for this run.");

        // Whatever was not searched is said, so that an empty or short result never passes for complete recall.
        IReadOnlyList<MemoryStore.MemorySearchResult> found = [];
        string? note = null;
        if (messages is not null)
        {
            try
            {
                if (embedding is not null)
                {
                    found = await messages.SearchAsync(owner, agent, arguments.Query, arguments.Limit, cancellationToken, embedding, inContext,
                        Pool(arguments.Limit));
                    note = await PendingNoteAsync(messages, runId, cancellationToken);
                }
                else
                {
                    (found, words) = await messages.SearchWordsAsync(owner, agent, words, arguments.Limit, inContext, cancellationToken);
                    note = unavailable!.Message + " Everything was searched by words only: try other words before concluding that nothing is known.";
                }
                if (found.Count == 0 && inContext is not null) note = ToolResultNote.Join(note, InContextNote);
            }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested && (pages.Count > 0 || IsTimeout(exception)))
            {
                if (logger?.IsEnabled(LogLevel.Warning) == true)
                    logger.LogWarning(exception, "The message part of memory_search failed for run {RunId}; {ResultCount} saved memories returned",
                        runId, pages.Count);
                note = (unavailable is null ? "" : unavailable.Message + " ") + "The search through earlier messages "
                    + (IsTimeout(exception) ? "took too long" : "failed")
                    + "; only saved memories were searched, so missing results are not proof of absence.";
            }
        }
        Found[] pageHits = [.. pages.Select(OfPage)];
        var hits = Merge(pageHits,
            [.. found.Take(arguments.Limit).Where(message => texts.Add(MemoryRecallSearch.NormalizeBody(message.Content))).Select(OfMessage)],
            arguments.Limit, hit => hit.Score);
        if (embedding is not null)
            hits = await RerankedAsync(hits,
                // Both begin with the same pages; those keep the passages they are shown with.
                [.. pageHits, .. MemoryRecallSearch.ToolResults(saved.Candidates, Pool(arguments.Limit), words, new HashSet<string>(StringComparer.Ordinal))
                    .Skip(pageHits.Length).Select(OfPage)],
                [.. found.Select(OfMessage)], arguments, words, runId, cancellationToken);
        var sources = messages is null ? new Dictionary<Guid, MessageSource>()
            : await messages.SourcesAsync(owner, [.. hits.Where(hit => hit.Message is not null).Select(hit => hit.Message!.SourceMessageId)], cancellationToken);
        var results = hits.Select(hit => hit.Page is { } page ? Result(page) : Result(hit.Message!, words, sources)).ToArray();
        var waiting = await WaitingAsync(words, [.. hits.Select(hit => hit.Page?.Id ?? hit.Message!.Id)], cancellationToken);
        return ModelInputJson.SerializeStored(new
        {
            results,
            requested_changes = waiting,
            note = ToolResultNote.Join(waiting is null ? null : WaitingNote, note)
        });

        Found OfPage(MemoryRecallSearch.PageHit page) => new(Score(page.Cosine, page.Text, 1), Page: page);
        Found OfMessage(MemoryStore.MemorySearchResult message) =>
            new(Score(message.SemanticScore, message.Content, message.RecencyScore), Message: message);

        // The same sum for both sides (the messages' own, MemoryStore.SearchSql); a page is as good as new. Null: found by
        // words while its embedding is still made.
        double? Score(double? cosine, string text, double recency) =>
            (embedding is null ? words.Share(text) : cosine + 0.08 * words.Share(text)) + 0.02 * recency;
    }

    // How many hits of each side a reranker may choose from.
    private static int Pool(int limit) => Math.Min(2 * limit, MemoryTools.MaxLimit);

    /// <summary>
    /// The list with the places that are open to all hits given to the best by the reranking default
    /// (<see cref="MemoryRecallSelection"/>), or <paramref name="shown"/> as it is without one, when nothing can be chosen
    /// and when it fails. It reads what the model would be shown.
    /// </summary>
    private async Task<List<Found>> RerankedAsync(List<Found> shown, IReadOnlyList<Found> pages, IReadOnlyList<Found> found,
        MemoryTools.MemorySearchArguments arguments, RecallWords words, Guid runId, CancellationToken cancellationToken)
    {
        var bodies = pages.SelectMany(hit => hit.Page!.Bodies).ToHashSet(StringComparer.Ordinal);
        Found[] others = [.. found.Where(hit => shown.Contains(hit) || !bodies.Contains(MemoryRecallSearch.NormalizeBody(hit.Message!.Content)))];
        Found[] all = [.. shown, .. Merge(pages, others, pages.Count + others.Length, hit => hit.Score).Where(hit => !shown.Contains(hit))];
        MemoryRecallSelection.Hit[] hits = [.. all.Select(hit => new MemoryRecallSelection.Hit(hit.Page is not null, hit.Score is not null,
            hit.Page?.Bodies ?? [MemoryRecallSearch.NormalizeBody(hit.Message!.Content)]))];
        var open = MemoryRecallSelection.Open(hits, shown.Count, arguments.Limit);
        if (open.Length == 0) return shown;
        OptionalReranking.Reranker? reranker;
        try
        {
            reranker = await messages!.Reranking.FindAsync(owner, cancellationToken);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            if (logger?.IsEnabled(LogLevel.Warning) == true)
                logger.LogWarning(exception, "The reranking default could not be read for memory_search of run {RunId}", runId);
            return shown;
        }
        if (reranker is null) return shown;
        var started = Stopwatch.GetTimestamp();
        string[] documents = [.. open.Select(hit => all[hit].Page?.Snippet ?? words.Cut(all[hit].Message!.Content, MemoryTools.MaxSnippetLength).Text)];
        var scores = await OptionalReranking.ScoreAsync(reranker, MemoryTools.SearchName, arguments.Query, documents, RerankBudget, logger, cancellationToken);
        if (scores is null) return shown;
        var chosen = MemoryRecallSelection.Choose(hits, shown.Count, arguments.Limit, open, scores);
        if (logger?.IsEnabled(LogLevel.Information) == true)
            logger.LogInformation("memory_search of run {RunId}: {Documents} documents reranked in {Milliseconds} ms, {Changed} of {Results} results changed",
                runId, documents.Length, (int)Stopwatch.GetElapsedTime(started).TotalMilliseconds, chosen.Count(hit => hit >= shown.Count), chosen.Length);
        return [.. chosen.Select(hit => all[hit])];
    }

    private object Result(MemoryRecallSearch.PageHit page) => new
    {
        id = MemoryTools.StableId(page.Id),
        updated = Day(page.Updated),
        snippet = page.Snippet
    };

    private object Result(MemoryStore.MemorySearchResult message, RecallWords words, IReadOnlyDictionary<Guid, MessageSource> sources)
    {
        var part = words.Cut(message.Content, MemoryTools.MaxSnippetLength);
        // A conversation deleted since the search leaves the message without a source, as it does a memory_get of it.
        var source = sources.GetValueOrDefault(message.SourceMessageId);
        return new
        {
            id = MemoryTools.StableId(message.Id),
            when = When(message.CreatedAt),
            from = source?.From(message.Content, part.Position),
            conversation = source is null ? null : Title(source),
            snippet = part.Text
        };
    }

    /// <summary>
    /// One list of pages and messages, each side in its own order. From three results up a third of the places is kept for
    /// each side, so that pages never hide what was said and messages never hide a page; every other place, also one that a
    /// side does not need, goes to the better score, and with one or two results all do. The better score also stands first.
    /// A hit without a score (a page found by words while its embedding is made) stands where its side has it.
    /// </summary>
    internal static List<T> Merge<T>(IReadOnlyList<T> pages, IReadOnlyList<T> messages, int limit, Func<T, double?> score)
    {
        var (pageScores, messageScores) = (Standing(pages), Standing(messages));
        var merged = new List<(T Hit, bool Page, int Rank)>(pages.Count + messages.Count);
        for (int page = 0, message = 0; page < pages.Count || message < messages.Count;)
            if (message == messages.Count || page < pages.Count && pageScores[page] >= messageScores[message]) merged.Add((pages[page], true, page++));
            else merged.Add((messages[message], false, message++));
        var kept = KeptForEachSide(limit);
        var free = limit - Math.Min(kept, pages.Count) - Math.Min(kept, messages.Count);
        return [.. merged.Where(hit => hit.Rank < kept || free-- > 0).Select(hit => hit.Hit)];

        // A hit stands as high as the best one after it on its side: the side's own order is kept.
        double[] Standing(IReadOnlyList<T> side)
        {
            var standing = side.Select(hit => score(hit) ?? double.NaN).ToArray();
            for (var index = standing.Length - 2; index >= 0; index--)
                if (!(standing[index] >= standing[index + 1])) standing[index] = double.IsNaN(standing[index + 1]) ? standing[index] : standing[index + 1];
            for (var index = 0; index < standing.Length; index++)
                if (double.IsNaN(standing[index])) standing[index] = index == 0 ? double.PositiveInfinity : standing[index - 1];
            return standing;
        }
    }

    internal static int KeptForEachSide(int limit) => limit / 3;

    private static bool IsTimeout(Exception exception) =>
        exception is TimeoutException or NpgsqlException { InnerException: TimeoutException };

    private async Task<string?> PendingNoteAsync(MemoryStore store, Guid runId, CancellationToken cancellationToken)
    {
        try
        {
            var pending = await store.CountPendingIndexMessagesAsync(owner, agent, runId, cancellationToken);
            return pending == 0 ? null : (pending >= MemoryStore.MaxReportedPendingIndexMessages ? "At least " : "")
                + pending.ToString(System.Globalization.CultureInfo.InvariantCulture)
                + (pending == 1
                    ? " conversation message is still being indexed and is not searchable yet; "
                    : " conversation messages are still being indexed and are not searchable yet; ")
                + "retry later if older conversation details may matter.";
        }
        // Only this count is missing: the search itself was complete.
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            if (logger?.IsEnabled(LogLevel.Warning) == true)
                logger.LogWarning(exception, "The messages waiting for indexing could not be counted for run {RunId}", runId);
            return null;
        }
    }

    /// <summary>
    /// Corrections and removals the user asked for that curation has not applied: until then the memories still say the old
    /// thing. For a search, those about its words or naming a memory it found; else the newest.
    /// </summary>
    internal async Task<IReadOnlyList<object>?> WaitingAsync(RecallWords? words, IReadOnlyCollection<Guid> foundIds, CancellationToken cancellationToken)
    {
        if (edits is null) return null;
        var waiting = (await edits.ListWaitingChangesAsync(owner, agent, WaitingRead, cancellationToken))
            .Where(change => words is null || words.Found(change.Content) >= WaitingShare
                || foundIds.Any(id => change.Content.Contains(id.ToString("D"), StringComparison.OrdinalIgnoreCase)))
            .Take(WaitingShown).Select(object (change) => new
            {
                action = change.Action,
                when = When(change.CreatedAt),
                request = words is null ? TextBounds.Ellipsize(change.Content, WaitingLength) : words.Cut(change.Content, WaitingLength).Text
            }).ToArray();
        return waiting.Length == 0 ? null : waiting;
    }

    internal async Task<string> GetAsync(MemoryTools.MemoryGetArguments arguments, CancellationToken cancellationToken)
    {
        if (arguments.Source == "candidate" && edits is null) throw new InvalidOperationException("Memory tools are unavailable for this run.");
        if (arguments.Source is "memory" or "candidate" && edits is not null
            && await edits.GetReceiptAsync(owner, agent, arguments.Id, cancellationToken) is { } receipt)
            return MemoryTools.RequestResult(receipt, arguments.Note);
        if (arguments.Source is "memory" or "wiki" && wiki is not null
            && await wiki.GetByIdAsync(owner, agent, arguments.Id, cancellationToken) is { } page)
            return ModelInputJson.SerializeStored(new
            {
                found = true,
                memory = new { id = MemoryTools.StableId(page.Id), title = page.Title, path = page.Path, updated = Day(page.UpdatedAt), content = page.Markdown },
                note = arguments.Note
            });
        if (arguments.Source is "memory" or "message")
        {
            if (messages is null) throw new InvalidOperationException("Memory tools are unavailable for this run.");
            if (await messages.GetAsync(owner, agent, arguments.Id, cancellationToken) is { } message)
                return await MessageAsync(messages, message, arguments.Note, cancellationToken);
        }
        return ModelInputJson.SerializeStored(new { found = false, note = arguments.Note });
    }

    private async Task<string> MessageAsync(MemoryStore store, MemoryStore.MemoryRecord message, string? note, CancellationToken cancellationToken)
    {
        var (before, after) = await store.NeighboursAsync(owner, agent, message, NeighbourCount, MemoryTools.MaxSnippetLength + 1, cancellationToken);
        var sources = await store.SourcesAsync(owner,
            [message.SourceMessageId, .. before.Select(neighbour => neighbour.Id), .. after.Select(neighbour => neighbour.Id)], cancellationToken);
        var source = sources.GetValueOrDefault(message.SourceMessageId);
        return ModelInputJson.SerializeStored(new
        {
            found = true,
            memory = new
            {
                id = MemoryTools.StableId(message.Id),
                when = When(message.CreatedAt),
                from = source?.From(message.Content),
                conversation = source is null ? null : Title(source),
                content = message.Content
            },
            before = Side(before),
            after = Side(after),
            note
        });

        object[]? Side(IReadOnlyList<MemoryStore.Neighbour> side) => side.Count == 0 ? null : [.. side.Select(neighbour => new
        {
            from = sources.GetValueOrDefault(neighbour.Id)?.From(neighbour.Content),
            snippet = TextBounds.Ellipsize(neighbour.Content.Trim(), MemoryTools.MaxSnippetLength)
        })];
    }

    private string Title(MessageSource source) =>
        source.ConversationId == conversation ? "this conversation" : TextBounds.Ellipsize(source.Title, MaximumTitle);

    // As the status snapshot writes them, in the instance's time zone.
    private static string When(DateTime utc) =>
        RuntimeContextStatusService.LocalDateTime(DateTime.SpecifyKind(utc, DateTimeKind.Utc), InstanceTimeZone.Current);

    private static string Day(DateTime utc) =>
        InstanceTimeZone.Day(utc, InstanceTimeZone.Current).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
}
