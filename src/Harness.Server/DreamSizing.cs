// Dreaming's size policy (round 41, review/feature-audit-20261111/dream-chunk-r41.md). Admission sizes every chunk upfront
// from exact provider token counts against one limit: the provider's context less the completion allowance and margin,
// PromptTokenCap, and, after a rejected decision, the stage's narrowed budget. A rejected chunk narrows by its measured
// size, not its message count: the retry budget is half its source tokens, so every retry is at most half as large; a
// message larger than the budget is read in character segments of at most that size at once, and the messages before
// it are read on their own first (production 2026-11-16: halving a 27-message page by count re-sent the same two
// 128 KiB-attachment messages five times as 177-187k-token prompts).
internal static class DreamSizing
{
    // The most prompt tokens one Dream review reads, below the provider-derived limit. int.MaxValue: the whole context
    // (unchanged until round 41's A/B selects a value).
    internal const int PromptTokenCap = int.MaxValue;

    // The text bytes of each attachment projected into a Dream page. MaxTextBytesPerAttachment: unchanged until round
    // 41's A/B selects a value. Memory indexing keeps its own bound.
    internal const int AttachmentTextBytes = AttachmentIndexProjection.MaxTextBytesPerAttachment;

    // A rejected single message (or segment) at or below this many source tokens is recorded unprocessable; above it, the
    // message is read in halves. Also the size below which a narrowed budget never splits a message (a message this
    // small is read whole) and the budget a retired unprocessable message restarts the stage at. 2,048 tokens is a few
    // screens of text, where a further split stops isolating anything.
    internal const int MinSegmentTokens = 2_048;

    // The narrowed source-token budget after a rejected chunk of this many source tokens.
    internal static int NarrowedBudget(int rejectedSourceTokens) => Math.Max(1, rejectedSourceTokens / 2);

    // Whether a rejected chunk narrows (else its single message is recorded unprocessable).
    internal static bool Narrows(int admittedMessages, int rejectedSourceTokens) =>
        admittedMessages > 1 || rejectedSourceTokens > MinSegmentTokens;

    // Schema 44: the narrowed budget is a token count (stage_chunk_tokens) instead of a message count
    // (stage_chunk_limit). A page narrowed under the old rule keeps its rejected range; its next chunk is read at full
    // size and, if rejected again, narrows by measured size.
    internal const string SchemaSql = """
        ALTER TABLE memory_dream_pages ADD COLUMN IF NOT EXISTS stage_chunk_tokens integer;
        DO $dream_sizing$ BEGIN
            ALTER TABLE memory_dream_pages ADD CONSTRAINT memory_dream_pages_stage_chunk_tokens_check
                CHECK (stage_chunk_tokens IS NULL OR stage_chunk_tokens > 0);
        EXCEPTION WHEN duplicate_object THEN NULL; END $dream_sizing$;
        ALTER TABLE memory_dream_pages DROP COLUMN IF EXISTS stage_chunk_limit;
        """;
}
