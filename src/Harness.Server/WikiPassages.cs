using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Markdig;
using Markdig.Syntax;
using Npgsql;
using NpgsqlTypes;

/// <summary>
/// The Wiki passage index (docs/memory.md#wiki-passages): each page split on its headings into passages of at most about
/// <see cref="TargetLength"/> characters, each with a contextual header (<c>Page: TITLE › SECTION</c>) so it keeps its meaning
/// outside its page. Recall (memory_search and active memory) ranks passages, not whole pages.
/// </summary>
internal static partial class WikiPassages
{
    internal const int TargetLength = 600;
    // A single sentence or word longer than the target is cut here; the column bound leaves room above it.
    internal const int MaximumContentLength = 700;
    internal const int MaximumStoredContentLength = 1000;
    internal const int MaximumHeaderLength = 512;
    internal const int MaximumPassages = 4096;
    internal const string SectionSeparator = " › ";

    private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder().UsePipeTables().UseAutoLinks().Build();

    internal sealed record Passage(int Ordinal, string Header, string Content);

    /// <summary>The page's passages in reading order: deterministic for one title and body.</summary>
    internal static IReadOnlyList<Passage> Split(string title, string markdown)
    {
        ArgumentNullException.ThrowIfNull(title);
        ArgumentNullException.ThrowIfNull(markdown);
        var document = Markdown.Parse(markdown, Pipeline);
        var passages = new List<Passage>();
        var headings = new List<(int Level, string Text)>();
        var blocks = new List<string>();
        void Flush()
        {
            if (blocks.Count == 0) return;
            var header = Header(title, headings);
            foreach (var content in Pack(blocks))
            {
                if (passages.Count == MaximumPassages) break;
                passages.Add(new(passages.Count, header, content));
            }
            blocks.Clear();
        }
        foreach (var block in document)
        {
            if (block is HeadingBlock heading)
            {
                Flush();
                while (headings.Count > 0 && headings[^1].Level >= heading.Level) headings.RemoveAt(headings.Count - 1);
                var text = HeadingText(Source(markdown, heading), heading.IsSetext);
                if (text.Length > 0) headings.Add((heading.Level, text));
                continue;
            }
            if (block is ThematicBreakBlock or LinkReferenceDefinitionGroup) continue;
            var source = Source(markdown, block).Trim();
            if (source.Length > 0) blocks.Add(source);
        }
        Flush();
        return passages;
    }

    private static string Source(string markdown, Block block)
    {
        if (block.Span.IsEmpty || block.Span.Start < 0) return "";
        var end = Math.Min(block.Span.End, markdown.Length - 1);
        return end < block.Span.Start ? "" : markdown[block.Span.Start..(end + 1)];
    }

    // "## Title ##" -> "Title"; a setext heading's underline is dropped. A '#' that is part of the title ("## C#") stays:
    // only a closing run after a space closes the heading.
    private static string HeadingText(string source, bool setext)
    {
        var line = source.Split('\n')[0].Trim();
        if (setext) return Collapse(line);
        line = line.TrimStart('#');
        var title = line.TrimEnd('#');
        return Collapse(title.Length == 0 || title[^1] is ' ' or '\t' ? title : line);
    }

    private static string Header(string title, List<(int Level, string Text)> headings)
    {
        var sections = headings.Select(heading => heading.Text).ToList();
        // A leading heading that repeats the page title adds nothing to the context.
        if (sections.Count > 0 && string.Equals(sections[0], title.Trim(), StringComparison.OrdinalIgnoreCase)) sections.RemoveAt(0);
        var header = "Page: " + Collapse(title) + (sections.Count == 0 ? "" : SectionSeparator + string.Join(SectionSeparator, sections));
        return TextBounds.Truncate(header, MaximumHeaderLength);
    }

    // Blocks are joined while they fit; a longer block is cut at lines, then sentences, then words.
    private static IEnumerable<string> Pack(IReadOnlyList<string> blocks)
    {
        var current = new StringBuilder();
        foreach (var piece in blocks.SelectMany(block => Cut(block, TargetLength)))
        {
            if (current.Length > 0 && current.Length + 2 + piece.Length > TargetLength)
            {
                yield return current.ToString();
                current.Clear();
            }
            if (current.Length > 0) current.Append("\n\n");
            current.Append(piece);
        }
        if (current.Length > 0) yield return current.ToString();
    }

    internal static IEnumerable<string> Cut(string text, int limit)
    {
        if (text.Length <= limit)
        {
            yield return text;
            yield break;
        }
        foreach (var part in Group(text.Split('\n').Select(line => line.TrimEnd()).Where(line => line.Length > 0), "\n", limit,
                     line => Group(SentenceBreak().Split(line), " ", limit, sentence => Words(sentence, limit))))
            yield return part;
    }

    // Joins units up to the limit; a unit above it is cut further by split.
    private static IEnumerable<string> Group(IEnumerable<string> units, string separator, int limit, Func<string, IEnumerable<string>> split)
    {
        var current = new StringBuilder();
        foreach (var unit in units.SelectMany(unit => unit.Length > limit ? split(unit) : [unit]))
        {
            if (current.Length > 0 && current.Length + separator.Length + unit.Length > limit)
            {
                yield return current.ToString();
                current.Clear();
            }
            if (current.Length > 0) current.Append(separator);
            current.Append(unit);
        }
        if (current.Length > 0) yield return current.ToString();
    }

    private static IEnumerable<string> Words(string text, int limit)
    {
        var current = new StringBuilder();
        foreach (var word in text.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            var rest = word;
            // A single unbroken run (a long URL) is cut by length, never inside a surrogate pair.
            while (rest.Length > MaximumContentLength)
            {
                if (current.Length > 0) { yield return current.ToString(); current.Clear(); }
                var cut = TextBounds.Truncate(rest, limit);
                yield return cut;
                rest = rest[cut.Length..];
            }
            if (current.Length > 0 && current.Length + 1 + rest.Length > limit)
            {
                yield return current.ToString();
                current.Clear();
            }
            if (current.Length > 0) current.Append(' ');
            current.Append(rest);
        }
        if (current.Length > 0) yield return current.ToString();
    }

    private static string Collapse(string text) => WhiteSpace().Replace(text, " ").Trim();

    /// <summary>The text embedded for a passage: its header carries the page and section.</summary>
    internal static string EmbeddingText(string header, string content) => header + "\n" + content;

    [GeneratedRegex(@"(?<=[.!?])\s+", RegexOptions.CultureInvariant)]
    private static partial Regex SentenceBreak();

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex WhiteSpace();
}

internal sealed partial class MemoryStore
{
    private readonly OwnerRotation _passageClaimRotation = new();
    private const int PassageEmbeddingBatch = 32;
    private static readonly TimeSpan PassageLease = TimeSpan.FromMinutes(10);

    /// <summary>When the earliest passage job in retry backoff becomes due, after a pass found none ready.</summary>
    internal TimeSpan? NextPassageJobDue { get; private set; }

    private sealed record PassageJob(Guid PageId, Guid LeaseId, Guid OwnerUserId);

    /// <summary>
    /// One page's passages: re-split at the page's current revision (a vector is kept when its passage text did not
    /// change), then embedded with the current profile. Passages are searchable lexically as soon as they are written;
    /// without an embedding provider the job still completes, and a later profile change re-queues the page.
    /// </summary>
    internal async Task<bool> ProcessNextWikiPassageJobAsync(CancellationToken cancellationToken)
    {
        PassageJob? job = null;
        TimeSpan? due = null;
        foreach (var owner in _passageClaimRotation.Order(await AccountDirectory.OwnersWithWikiPassageJobsAsync(_connectionString, cancellationToken)))
        {
            _passageClaimRotation.Served(owner);
            var claim = await ClaimNextPassageJobAsync(owner, cancellationToken);
            if ((job = claim.Job) is not null) break;
            if (claim.NextDue is { } next && (due is null || next < due)) due = next;
        }
        NextPassageJobDue = due;
        if (job is null) return false;
        using var work = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        work.CancelAfter(PassageLease - TimeSpan.FromMinutes(1));
        ProviderConfig? embeddingProvider = null;
        try
        {
            if (await WritePassagesAsync(job, work.Token) is not { } page)
                return true;
            EmbeddingProviderSnapshot provider;
            try { provider = await ResolveProviderAsync(job.OwnerUserId, work.Token); }
            catch (EmbeddingConfigurationFailure)
            {
                // No usable embedding profile: the passages stay lexical until one is configured (backfill re-queues them).
                await PassageJobCommandAsync("DELETE FROM memory_wiki_passage_jobs WHERE page_id=@page AND lease_id=@lease", job, work.Token);
                return true;
            }
            embeddingProvider = provider.Provider;
            if (_outages?.Get(provider.ProviderId) is { } outage)
            {
                await DeferPassageJobAsync(job, outage.NextAttemptAt, work.Token);
                return true;
            }
            var pending = await ReadUnembeddedPassagesAsync(job, page.Revision, provider.Fingerprint, work.Token);
            var embedding = _providerAdapters.ResolveCapability<IProviderEmbeddingCapability>(provider.Provider.Type);
            foreach (var batch in pending.Chunk(PassageEmbeddingBatch))
            {
                using var operation = CancellationTokenSource.CreateLinkedTokenSource(work.Token);
                operation.CancelAfter(provider.Provider.RequestTimeout);
                var inputs = batch.Select(passage => EmbeddingTaskFormats.Document(provider.Provider, page.Title,
                    WikiPassages.EmbeddingText(passage.Header, passage.Content))).ToArray();
                var vectors = await embedding.EmbedBatchAsync(provider.Provider, inputs, provider.Dimensions, operation.Token);
                if (vectors.Count != batch.Length) throw new ProviderProtocolException("Embedding batch count was inconsistent.");
                foreach (var vector in vectors) ProviderResultContract.ValidateEmbedding(vector, provider.Dimensions);
                if (!await StorePassageVectorsAsync(job, page.Revision, provider, batch, vectors, work.Token)) return true;
            }
            await PassageJobCommandAsync("DELETE FROM memory_wiki_passage_jobs WHERE page_id=@page AND lease_id=@lease", job, work.Token);
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await PassageJobCommandAsync("UPDATE memory_wiki_passage_jobs SET lease_id=NULL, locked_at=NULL WHERE page_id=@page AND lease_id=@lease",
                job, CancellationToken.None);
            throw;
        }
        catch (Exception exception)
        {
            if (exception is EmbeddingDimensionMismatchException)
                Volatile.Write(ref _embeddingSpaceVerificationRequested, 1);
            var outageFailure = embeddingProvider is not null && _outages is not null
                && ProviderOutageSchedule.Participates(embeddingProvider.Type) && !cancellationToken.IsCancellationRequested
                ? EmbeddingOutage(exception) : null;
            if (outageFailure is not null)
            {
                var outage = await _outages!.ReportAsync(embeddingProvider!, job.OwnerUserId, outageFailure, cancellationToken);
                await DeferPassageJobAsync(job, outage.NextAttemptAt, cancellationToken);
                return true;
            }
            // Bounded backoff, never abandoned: one job per page, and a fixed provider resumes it.
            await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, job.OwnerUserId, cancellationToken);
            await using var retry = new NpgsqlCommand("""
                UPDATE memory_wiki_passage_jobs SET attempts=LEAST(attempts+1, 1000000), lease_id=NULL, locked_at=NULL,
                    available_at=clock_timestamp() + make_interval(secs => LEAST(3600, power(2, LEAST(attempts, 12))::integer)),
                    last_error=@error
                WHERE page_id=@page AND lease_id=@lease;
                """, ownerDb.Connection);
            retry.Parameters.AddWithValue("page", job.PageId);
            retry.Parameters.AddWithValue("lease", job.LeaseId);
            retry.Parameters.AddWithValue("error", TextBounds.BoundDiagnostic(MemoryIndexFailurePolicy.Classify(exception).Error, MaxIndexErrorLength));
            await retry.ExecuteNonQueryAsync(cancellationToken);
            return true;
        }
    }

    private async Task<(PassageJob? Job, TimeSpan? NextDue)> ClaimNextPassageJobAsync(Guid owner, CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, owner, cancellationToken);
        await using var command = new NpgsqlCommand("""
            WITH candidate AS (
                SELECT job.page_id FROM memory_wiki_passage_jobs job
                WHERE job.owner_user_id=@owner AND job.available_at<=clock_timestamp()
                  AND (job.locked_at IS NULL OR job.locked_at<clock_timestamp()-@lease_time)
                ORDER BY job.available_at, job.page_id
                FOR UPDATE SKIP LOCKED LIMIT 1
            ), claimed AS (
                UPDATE memory_wiki_passage_jobs job SET lease_id=gen_random_uuid(), locked_at=clock_timestamp()
                FROM candidate WHERE job.page_id=candidate.page_id
                RETURNING job.page_id, job.lease_id
            )
            SELECT claimed.page_id, claimed.lease_id,
                CASE WHEN claimed.page_id IS NULL THEN (
                    SELECT later.available_at-clock_timestamp() FROM memory_wiki_passage_jobs later
                    WHERE later.owner_user_id=@owner AND later.available_at>clock_timestamp()
                    ORDER BY later.available_at LIMIT 1) END
            FROM (SELECT 1) one LEFT JOIN claimed ON TRUE;
            """, ownerDb.Connection);
        command.Parameters.AddWithValue("owner", owner);
        command.Parameters.AddWithValue("lease_time", PassageLease);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        return reader.IsDBNull(0)
            ? (null, reader.IsDBNull(2) ? null : reader.GetTimeSpan(2))
            : (new PassageJob(reader.GetGuid(0), reader.GetGuid(1), owner), null);
    }

    private sealed record PassagePage(string Title, long Revision);

    private sealed record PendingPassage(int Ordinal, string Header, string Content);

    // Splits the page and replaces its passages at that revision in one statement fenced by the revision and the lease.
    // Null when the job is finished (the page is gone) or was superseded by a newer write (the trigger re-armed it).
    private async Task<PassagePage?> WritePassagesAsync(PassageJob job, CancellationToken cancellationToken)
    {
        string title, markdown;
        long revision;
        await using (var read = await OwnerDb.ScopeAsync(_connectionString, job.OwnerUserId, cancellationToken))
        {
            await using var page = new NpgsqlCommand(
                "SELECT title, markdown, revision FROM agent_memory_wiki_pages WHERE id=@page AND owner_user_id=@owner", read.Connection);
            page.Parameters.AddWithValue("page", job.PageId);
            page.Parameters.AddWithValue("owner", job.OwnerUserId);
            await using var reader = await page.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                await reader.DisposeAsync();
                // A deleted page cascades its job; nothing else to do.
                return null;
            }
            (title, markdown, revision) = (reader.GetString(0), reader.GetString(1), reader.GetInt64(2));
        }
        var passages = WikiPassages.Split(title, markdown);
        await using var ownerDb = await OwnerDb.BeginAsync(_connectionString, job.OwnerUserId, cancellationToken);
        // The page before its job, as everything that writes a page locks them (its trigger re-arms the job).
        await using (var lease = new NpgsqlCommand("""
            SELECT 1 FROM memory_wiki_passage_jobs job JOIN agent_memory_wiki_pages page ON page.id=job.page_id
            WHERE job.page_id=@page AND job.lease_id=@lease AND page.revision=@revision
            FOR UPDATE OF page, job;
            """, ownerDb.Connection, ownerDb.Transaction))
        {
            lease.Parameters.AddWithValue("page", job.PageId);
            lease.Parameters.AddWithValue("lease", job.LeaseId);
            lease.Parameters.AddWithValue("revision", revision);
            if (await lease.ExecuteScalarAsync(cancellationToken) is null)
            {
                // A newer write re-armed the job (or another worker took the lease after expiry); release ours only.
                await ownerDb.Transaction.RollbackAsync(cancellationToken);
                await PassageJobCommandAsync("UPDATE memory_wiki_passage_jobs SET lease_id=NULL, locked_at=NULL WHERE page_id=@page AND lease_id=@lease",
                    job, cancellationToken);
                return null;
            }
        }
        await using (var write = new NpgsqlCommand("""
            WITH incoming AS (
                SELECT * FROM unnest(@ordinals::integer[], @headers::text[], @contents::text[]) AS n(ordinal, header, content)
            ), upserted AS (
                INSERT INTO memory_wiki_passages (page_id, owner_user_id, agent_id, page_revision, ordinal, header, content)
                SELECT page.id, page.owner_user_id, page.agent_id, page.revision, n.ordinal, n.header, n.content
                FROM incoming n CROSS JOIN agent_memory_wiki_pages page WHERE page.id=@page
                ON CONFLICT (page_id, ordinal) DO UPDATE SET
                    page_revision=EXCLUDED.page_revision, header=EXCLUDED.header, content=EXCLUDED.content,
                    -- An unchanged passage keeps its vector; a changed one waits for its own.
                    embedding=CASE WHEN memory_wiki_passages.header=EXCLUDED.header AND memory_wiki_passages.content=EXCLUDED.content
                        THEN memory_wiki_passages.embedding END,
                    embedding_fingerprint=CASE WHEN memory_wiki_passages.header=EXCLUDED.header AND memory_wiki_passages.content=EXCLUDED.content
                        THEN memory_wiki_passages.embedding_fingerprint END,
                    embedding_dimensions=CASE WHEN memory_wiki_passages.header=EXCLUDED.header AND memory_wiki_passages.content=EXCLUDED.content
                        THEN memory_wiki_passages.embedding_dimensions END
                RETURNING 1
            )
            DELETE FROM memory_wiki_passages WHERE page_id=@page AND ordinal>=@count;
            """, ownerDb.Connection, ownerDb.Transaction))
        {
            write.Parameters.AddWithValue("page", job.PageId);
            write.Parameters.AddWithValue("count", passages.Count);
            write.Parameters.AddWithValue("ordinals", passages.Select(passage => passage.Ordinal).ToArray());
            write.Parameters.AddWithValue("headers", passages.Select(passage => passage.Header).ToArray());
            write.Parameters.AddWithValue("contents", passages.Select(passage => passage.Content).ToArray());
            await write.ExecuteNonQueryAsync(cancellationToken);
        }
        await ownerDb.CommitAsync(cancellationToken);
        return new(title, revision);
    }

    private async Task<IReadOnlyList<PendingPassage>> ReadUnembeddedPassagesAsync(PassageJob job, long revision, byte[] fingerprint,
        CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, job.OwnerUserId, cancellationToken);
        await using var command = new NpgsqlCommand("""
            SELECT ordinal, header, content FROM memory_wiki_passages
            WHERE page_id=@page AND page_revision=@revision AND embedding_fingerprint IS DISTINCT FROM @fingerprint
            ORDER BY ordinal;
            """, ownerDb.Connection);
        command.Parameters.AddWithValue("page", job.PageId);
        command.Parameters.AddWithValue("revision", revision);
        command.Parameters.AddWithValue("fingerprint", NpgsqlDbType.Bytea, fingerprint);
        var result = new List<PendingPassage>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) result.Add(new(reader.GetInt32(0), reader.GetString(1), reader.GetString(2)));
        return result;
    }

    // Publishes vectors only for passages that still have the embedded text at that revision, under the current
    // profile (the provider row held in share mode, as message vectors are), while the lease is ours.
    private async Task<bool> StorePassageVectorsAsync(PassageJob job, long revision, EmbeddingProviderSnapshot provider,
        IReadOnlyList<PendingPassage> passages, IReadOnlyList<float[]> vectors, CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.BeginAsync(_connectionString, job.OwnerUserId, cancellationToken);
        // The page before its job here too: a page's deletion holds the page while its cascade takes the passages, then the job.
        await using (var lease = new NpgsqlCommand("""
            SELECT 1 FROM memory_wiki_passage_jobs job JOIN agent_memory_wiki_pages page ON page.id=job.page_id
            WHERE job.page_id=@page AND job.lease_id=@lease
            FOR KEY SHARE OF page FOR UPDATE OF job;
            """, ownerDb.Connection, ownerDb.Transaction))
        {
            lease.Parameters.AddWithValue("page", job.PageId);
            lease.Parameters.AddWithValue("lease", job.LeaseId);
            if (await lease.ExecuteScalarAsync(cancellationToken) is null) return false;
        }
        if (!await EmbeddingIndexProfile.LockCurrentAsync(ownerDb.Connection, ownerDb.Transaction, provider.Fingerprint, cancellationToken))
            return false;
        await using (var store = new NpgsqlCommand("""
            UPDATE memory_wiki_passages passage
            SET embedding=n.embedding::public.vector, embedding_fingerprint=@fingerprint, embedding_dimensions=@dimensions
            FROM unnest(@ordinals::integer[], @headers::text[], @contents::text[], @embeddings::text[]) AS n(ordinal, header, content, embedding)
            WHERE passage.page_id=@page AND passage.page_revision=@revision AND passage.ordinal=n.ordinal
              AND passage.header=n.header AND passage.content=n.content;
            """, ownerDb.Connection, ownerDb.Transaction))
        {
            store.Parameters.AddWithValue("page", job.PageId);
            store.Parameters.AddWithValue("revision", revision);
            store.Parameters.AddWithValue("fingerprint", NpgsqlDbType.Bytea, provider.Fingerprint);
            store.Parameters.AddWithValue("dimensions", provider.Dimensions);
            store.Parameters.AddWithValue("ordinals", passages.Select(passage => passage.Ordinal).ToArray());
            store.Parameters.AddWithValue("headers", passages.Select(passage => passage.Header).ToArray());
            store.Parameters.AddWithValue("contents", passages.Select(passage => passage.Content).ToArray());
            store.Parameters.AddWithValue("embeddings", vectors.Select(vector => ToVectorLiteral(vector)).ToArray());
            await store.ExecuteNonQueryAsync(cancellationToken);
        }
        await ownerDb.CommitAsync(cancellationToken);
        return true;
    }

    private async Task DeferPassageJobAsync(PassageJob job, DateTime until, CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, job.OwnerUserId, cancellationToken);
        await using var command = new NpgsqlCommand("""
            UPDATE memory_wiki_passage_jobs SET lease_id=NULL, locked_at=NULL,
                available_at=GREATEST(@until, clock_timestamp() + @recheck)
            WHERE page_id=@page AND lease_id=@lease;
            """, ownerDb.Connection);
        command.Parameters.AddWithValue("page", job.PageId);
        command.Parameters.AddWithValue("lease", job.LeaseId);
        command.Parameters.AddWithValue("until", until);
        command.Parameters.AddWithValue("recheck", BackgroundProviderLoadGate.RecheckDelay);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private async Task PassageJobCommandAsync(string sql, PassageJob job, CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, job.OwnerUserId, cancellationToken);
        await using var command = new NpgsqlCommand(sql, ownerDb.Connection);
        command.Parameters.AddWithValue("page", job.PageId);
        command.Parameters.AddWithValue("lease", job.LeaseId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    // After the embedding profile changed for an owner: every page whose current passages lack a vector of the profile
    // (or that has none at its revision) is queued again. Pages already current are left alone.
    private async Task EnqueueStalePassagesAsync(Guid owner, CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, owner, cancellationToken);
        await using var command = new NpgsqlCommand($"""
            WITH {EmbeddingProfilesSql}
            INSERT INTO memory_wiki_passage_jobs (page_id, owner_user_id, agent_id)
            SELECT page.id, page.owner_user_id, page.agent_id FROM agent_memory_wiki_pages page
            LEFT JOIN embedding_profiles profile ON TRUE
            WHERE page.owner_user_id=@owner
              AND (NOT EXISTS (SELECT 1 FROM memory_wiki_passages passage
                      WHERE passage.page_id=page.id AND passage.page_revision=page.revision)
                   OR (profile.id IS NOT NULL AND EXISTS (SELECT 1 FROM memory_wiki_passages passage
                      WHERE passage.page_id=page.id AND passage.page_revision=page.revision
                        AND passage.embedding_fingerprint IS DISTINCT FROM profile.profile_fingerprint)))
            ON CONFLICT (page_id) DO NOTHING;
            """, ownerDb.Connection);
        command.Parameters.AddWithValue("owner", owner);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
