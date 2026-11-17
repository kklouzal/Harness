// Dreaming's self-tuning start budget (round 45, review/feature-audit-20261111/dream-chunk-r41.md "Self-tuning start
// budget"). Production cannot measure extraction quality, only whether a chunk drew a valid decision; so this tunes for one
// thing: fewer full-size generations wasted on a first attempt that is then rejected. It never shrinks a chunk for
// quality, never below FloorTokens, and never above the provider limit (DreamSizing.PromptTokenCap stays the ceiling).
//
// Every chunk attempt is recorded (memory_dream_attempts). The evidence is the owner's attempts of the last Window with
// the same provider and model, pooled across agents: whether a chunk is rejected for size is a property of the model at a
// prompt size, and per-agent data is too sparse (production 2026-11-14..16: 0-34 Dream calls per agent per night; the
// prompts over 100k tokens come from two agents).
//
// - A rejection counts as size-related only when narrowing alone cleared it: its retry range was later passed by valid
//   decisions with no message in it recorded unprocessable. A range that ends in an unprocessable message failed for its
//   content; one not yet passed is undecided. Neither counts.
// - Sizes at or above x are failing when at least MinRejections size-related rejections and more of them than accepted
//   attempts were at or above x (a rejection there is more likely than not, on at least two independent rejections; a
//   single one is already handled by narrowing).
// - The start budget is the largest recorded size below the smallest failing size, at least FloorTokens. With no failing
//   size there is none: a chunk fills the provider limit.
// - Recovery: while a budget holds, the first fresh chunk after ProbeInterval without any attempt above it is read at the
//   provider limit (a probe). An accepted probe counts against the failing sizes, so two accepted probes outweigh two
//   rejections; evidence also expires after Window. A random model failure therefore never ratchets the budget down for
//   good, and a size that keeps failing costs at most one rejected probe a day. The page that probed keeps probing while
//   its own attempts above the budget are accepted (its accepted attempts do not block it), so its skill review cuts the
//   same chunks as its memory review and keeps their shared prefix cache; any rejection above the budget stops it.
internal static class DreamSelfTuning
{
    // Below this many source tokens the budget never goes: production reads the common 38-42k-token pages routinely
    // (dream-chunk-r41.md), so a smaller chunk would be a quality decision this rule may not make.
    internal const int FloorTokens = 32_768;
    internal const int MinRejections = 2;
    internal static readonly TimeSpan Window = TimeSpan.FromDays(7);
    internal static readonly TimeSpan ProbeInterval = TimeSpan.FromHours(24);
    // Retention: an owner's attempts older than Window are deleted with that owner's next recorded attempt, and an owner
    // never keeps more than RowCap (newest kept; production records well under a hundred a day). Attempts are deleted with
    // their page (and so their conversation), their run and their account.
    internal const int RowCap = 4_096;

    // Which limit sized the attempt.
    internal const string ProviderLimit = "provider";
    internal const string AdaptiveLimit = "adaptive";
    internal const string ProbeLimit = "probe";
    internal const string NarrowedLimit = "narrowed";

    internal const string Accepted = "accepted";
    internal const string Narrowed = "narrowed";
    internal const string Unprocessable = "unprocessable";

    // Why a chunk drew no valid decision (recorded for diagnosis; the rule uses the narrowing outcome, not the kind).
    internal const string InvalidDecision = "invalid_decision";
    internal const string CorrectionDoesNotFit = "correction_does_not_fit";
    internal const string OutputLimit = "output_limit";
    internal const string UnusableCompletion = "unusable_completion";

    // One attempt as the coordinator reports it; the store adds page, run, agent, stage, cursor, range end and outcome.
    // Generations: provider generations spent (2 when the correction ran).
    internal sealed record Attempt(
        Guid ProviderId, string Model, string LimitSource, int SourceTokens, int PromptTokens,
        string? Rejection, int Generations);

    // A recorded attempt as the rule reads it, oldest first. EndItem: the cursor after an accepted attempt (equal to
    // ItemCursor for a segment that did not finish its message), the retry range's end after a rejected one.
    internal sealed record Evidence(
        Guid PageId, int Stage, int ItemCursor, int EndItem, int SourceTokens, string Outcome, TimeSpan Age);

    // Tokens: the start budget in source tokens (null: none). Probe: this fresh chunk lifts it.
    internal readonly record struct StartBudget(int? Tokens, bool Probe);

    // page: the page being sized (its own accepted attempts do not block its probe).
    internal static StartBudget Evaluate(IReadOnlyList<Evidence> attempts, Guid page)
    {
        var accepted = new List<int>();
        var rejected = new List<int>();
        var byStage = attempts.Select((attempt, index) => (attempt, index))
            .GroupBy(entry => (entry.attempt.PageId, entry.attempt.Stage))
            .ToDictionary(group => group.Key, group => group.Select(entry => entry.index).ToArray());
        for (var index = 0; index < attempts.Count; index++)
        {
            var attempt = attempts[index];
            if (attempt.Outcome == Accepted) accepted.Add(attempt.SourceTokens);
            else if (attempt.Outcome == Narrowed && ClearedByNarrowing(index)) rejected.Add(attempt.SourceTokens);
        }
        if (rejected.Count < MinRejections) return new(null, false);
        accepted.Sort();
        rejected.Sort();
        var sizes = accepted.Concat(rejected).Distinct().Order().ToArray();
        for (var index = 0; index < sizes.Length; index++)
        {
            var failures = AtOrAbove(rejected, sizes[index]);
            if (failures < MinRejections || failures <= AtOrAbove(accepted, sizes[index])) continue;
            var budget = Math.Max(FloorTokens, index > 0 ? sizes[index - 1] : 0);
            return new(budget, !attempts.Any(attempt => attempt.SourceTokens > budget && attempt.Age < ProbeInterval
                && !(attempt.PageId == page && attempt.Outcome == Accepted)));
        }
        return new(null, false);

        bool ClearedByNarrowing(int rejectedIndex)
        {
            var range = attempts[rejectedIndex];
            foreach (var later in byStage[(range.PageId, range.Stage)].Where(later => later > rejectedIndex))
            {
                var attempt = attempts[later];
                if (attempt.Outcome == Unprocessable && attempt.ItemCursor >= range.ItemCursor && attempt.ItemCursor < range.EndItem)
                    return false;
                if (attempt.Outcome == Accepted && attempt.EndItem >= range.EndItem) return true;
            }
            return false;
        }

        static int AtOrAbove(List<int> sorted, int size)
        {
            var at = sorted.BinarySearch(size);
            if (at < 0) return sorted.Count - ~at;
            while (at > 0 && sorted[at - 1] == size) at--;
            return sorted.Count - at;
        }
    }

    // Schema 45.
    internal const string SchemaSql = """
        CREATE TABLE IF NOT EXISTS memory_dream_attempts (
            id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
            owner_user_id uuid NOT NULL REFERENCES users (id) ON DELETE CASCADE,
            agent_id uuid NOT NULL,
            maintenance_run_id uuid NOT NULL,
            page_id uuid NOT NULL,
            stage smallint NOT NULL CHECK (stage BETWEEN 1 AND 2),
            item_cursor integer NOT NULL CHECK (item_cursor >= 0),
            end_item integer NOT NULL,
            provider_id uuid NOT NULL,
            model text NOT NULL CHECK (char_length(model) BETWEEN 1 AND 500),
            limit_source text NOT NULL CHECK (limit_source IN ('provider', 'adaptive', 'probe', 'narrowed')),
            source_tokens integer NOT NULL CHECK (source_tokens >= 0),
            prompt_tokens integer NOT NULL,
            outcome text NOT NULL CHECK (outcome IN ('accepted', 'narrowed', 'unprocessable')),
            rejection text CHECK (rejection IN ('invalid_decision', 'correction_does_not_fit', 'output_limit', 'unusable_completion')),
            generations smallint NOT NULL CHECK (generations BETWEEN 1 AND 2),
            created_at timestamp with time zone NOT NULL DEFAULT clock_timestamp(),
            FOREIGN KEY (maintenance_run_id, owner_user_id, agent_id)
                REFERENCES memory_maintenance_runs (id, owner_user_id, agent_id) ON DELETE CASCADE,
            FOREIGN KEY (page_id, owner_user_id, agent_id)
                REFERENCES memory_dream_pages (id, owner_user_id, agent_id) ON DELETE CASCADE,
            CHECK (end_item >= item_cursor),
            CHECK (prompt_tokens >= source_tokens),
            CHECK ((outcome = 'accepted') = (rejection IS NULL))
        );
        CREATE INDEX IF NOT EXISTS memory_dream_attempts_scope_idx
            ON memory_dream_attempts (owner_user_id, provider_id, model, created_at);
        CREATE INDEX IF NOT EXISTS memory_dream_attempts_owner_idx ON memory_dream_attempts (owner_user_id, id);
        CREATE INDEX IF NOT EXISTS memory_dream_attempts_page_idx ON memory_dream_attempts (page_id);
        CREATE INDEX IF NOT EXISTS memory_dream_attempts_run_idx ON memory_dream_attempts (maintenance_run_id);
        """;

    // Records one attempt and applies the retention bound, inside the caller's transition.
    internal const string InsertSql = """
        INSERT INTO memory_dream_attempts (owner_user_id, agent_id, maintenance_run_id, page_id, stage, item_cursor,
            end_item, provider_id, model, limit_source, source_tokens, prompt_tokens, outcome, rejection, generations)
        VALUES (@owner_user_id, @agent_id, @id, @attempt_page_id, @attempt_stage, @attempt_item_cursor, @attempt_end_item,
            @attempt_provider_id, @attempt_model, @attempt_limit_source, @attempt_source_tokens, @attempt_prompt_tokens,
            @attempt_outcome, @attempt_rejection, @attempt_generations);
        DELETE FROM memory_dream_attempts
        WHERE owner_user_id=@owner_user_id AND created_at < clock_timestamp() - @attempt_window;
        DELETE FROM memory_dream_attempts
        WHERE owner_user_id=@owner_user_id AND id <= (
            SELECT id FROM memory_dream_attempts WHERE owner_user_id=@owner_user_id
            ORDER BY id DESC OFFSET @attempt_row_cap LIMIT 1);
        """;

    internal const string EvidenceSql = """
        SELECT page_id, stage, item_cursor, end_item, source_tokens, outcome,
               extract(epoch FROM clock_timestamp() - created_at)::double precision
        FROM memory_dream_attempts
        WHERE owner_user_id=@owner_user_id AND provider_id=@provider_id AND model=@model
          AND created_at >= clock_timestamp() - @window
        ORDER BY id;
        """;
}
