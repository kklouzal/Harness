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
    // The reranker reads so many hits of each side at most. Messages are then read as for so many results, 160 rows: with the
    // 48 of six results it found 6 of 768 measured answers less, and the query takes 5 ms longer at 20,000 messages (125 ms).
    private const int RerankedOfEachSide = MemoryRecallSearch.ListSize;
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
            new(Transcripts: false, ExcludeConversation: null, ExplicitRemembers: true, WholePageFallback: true, literal, words),
            MemoryRecallSearch.ListSize, cancellationToken);
        var texts = new HashSet<string>(StringComparer.Ordinal);
        var pages = MemoryRecallSearch.ToolResults(saved.Candidates, arguments.Limit, words, texts);
        if (pages.Count == 0 && messages is null) throw new InvalidOperationException("Memory tools are unavailable for this run.");

        // Whatever was not searched is said, so that an empty or short result never passes for complete recall.
        IReadOnlyList<MemoryStore.MemorySearchResult> read = [], found = [];
        string? note = null;
        var noMessage = false;
        var reranker = embedding is null ? null : await RerankerAsync(runId, cancellationToken);
        if (messages is not null)
        {
            try
            {
                if (embedding is not null)
                {
                    read = await messages.CandidatesAsync(owner, agent, arguments.Query, reranker is null ? arguments.Limit : RerankedOfEachSide,
                        cancellationToken, embedding, inContext);
                    found = MemoryStore.Diverse(MemoryStore.Nearest(read, arguments.Limit), arguments.Limit, inContext);
                    note = await PendingNoteAsync(messages, runId, cancellationToken);
                }
                else
                {
                    (found, words) = await messages.SearchWordsAsync(owner, agent, words, arguments.Limit, inContext, cancellationToken);
                    note = unavailable!.Message + " Everything was searched by words only: try other words before concluding that nothing is known.";
                }
                noMessage = found.Count == 0 && inContext is not null;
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
        var hits = Merge(
            [.. pages.Select(page => new Found(Score(page.Cosine, page.Text, 1), Page: page))],
            [.. found.Where(message => texts.Add(MemoryRecallSearch.NormalizeBody(message.Content)))
                .Select(message => new Found(Score(message.SemanticScore, message.Content, message.RecencyScore), Message: message))],
            arguments.Limit, hit => hit.Score);
        if (reranker is not null) hits = await RerankedAsync(reranker, hits, saved.Candidates, read, inContext, arguments, words, runId, cancellationToken);
        // The reranker may have chosen a message beyond those the list without it comes from.
        if (noMessage && hits.All(hit => hit.Message is null)) note = ToolResultNote.Join(note, InContextNote);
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

        // One scale for both sides (the messages' own, MemoryStore.SearchSql); a page is as good as new. Null: found by words
        // while its embedding is still made.
        double? Score(double? cosine, string text, double recency) =>
            (embedding is null ? words.Share(text) : cosine + 0.08 * words.Share(text)) + 0.02 * recency;
    }

    private async Task<OptionalReranking.Reranker?> RerankerAsync(Guid runId, CancellationToken cancellationToken)
    {
        try
        {
            return await messages!.Reranking.FindAsync(owner, cancellationToken);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            if (logger?.IsEnabled(LogLevel.Warning) == true)
                logger.LogWarning(exception, "The reranking default could not be read for memory_search of run {RunId}", runId);
            return null;
        }
    }

    /// <summary>
    /// The list by the reranker's scores, or <paramref name="shown"/>, the list without them, when nothing else was found and when
    /// there are none. The reranker reads the hits beyond the list too, each as the model would be shown it, and the best get the
    /// places by the rules of <see cref="Merge"/>. Only a page of the list without a score of its own (just saved, not
    /// indexed yet) keeps its place, and stands first.
    /// </summary>
    private async Task<List<Found>> RerankedAsync(OptionalReranking.Reranker reranker, List<Found> shown, IReadOnlyList<ActiveMemoryCandidate> saved,
        IReadOnlyList<MemoryStore.MemorySearchResult> read, MessagesInContext? inContext, MemoryTools.MemorySearchArguments arguments,
        RecallWords words, Guid runId, CancellationToken cancellationToken)
    {
        Found[] staying = [.. shown.Where(hit => hit.Score is null)];
        var texts = new HashSet<string>(StringComparer.Ordinal);
        var pages = MemoryRecallSearch.ToolResults(saved, RerankedOfEachSide, words, texts);
        var found = MemoryStore.Diverse(read, RerankedOfEachSide, inContext).Where(message => texts.Add(MemoryRecallSearch.NormalizeBody(message.Content))).ToArray();
        if (staying.Length == arguments.Limit || pages.Count + found.Length <= shown.Count) return shown;
        pages.RemoveAll(page => staying.Any(hit => hit.Page!.Id == page.Id));
        string[] documents = [.. pages.Select(page => page.Snippet), .. found.Select(message => words.Cut(message.Content, MemoryTools.MaxSnippetLength).Text)];
        var started = Stopwatch.GetTimestamp();
        var scores = await OptionalReranking.ScoreAsync(reranker, MemoryTools.SearchName, arguments.Query, documents, RerankBudget, logger, cancellationToken);
        if (scores is null) return shown;
        // OrderByDescending is stable: equal scores keep the order of the search.
        var best = Merge(
            [.. staying, .. pages.Select((page, index) => new Found(scores[index], Page: page)).OrderByDescending(hit => hit.Score)],
            [.. found.Select((message, index) => new Found(scores[pages.Count + index], Message: message)).OrderByDescending(hit => hit.Score)],
            arguments.Limit, hit => hit.Score ?? double.PositiveInfinity);
        if (logger?.IsEnabled(LogLevel.Information) == true)
            logger.LogInformation("memory_search of run {RunId}: {Documents} documents reranked in {Milliseconds} ms, {Changed} of {Results} results changed",
                runId, documents.Length, (int)Stopwatch.GetElapsedTime(started).TotalMilliseconds, best.Count(hit => !shown.Any(same => Id(same) == Id(hit))), best.Count);
        return best;

        static Guid Id(Found hit) => hit.Page?.Id ?? hit.Message!.Id;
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
        var kept = limit >= 3 ? limit / 3 : 0;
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
