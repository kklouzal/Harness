// Active attachments and their derived physical-retirement receipts share this
// provenance invariant. A deleted channel event may leave its native ID intact.
internal static class AttachmentProvenance
{
    internal const string ChannelSource = """
        (source_channel_event_id IS NULL AND native_source_attachment_id IS NULL)
        OR (native_source_attachment_id IS NOT NULL
            AND char_length(native_source_attachment_id) BETWEEN 1 AND 500)
        """;

    // A file the web composer manages: no tool made it and no channel event holds it. That is an upload or a command's
    // media, or a channel's file whose event is gone, which nothing can admit any more and the owner may remove. A channel
    // file whose event remains (not yet admitted, or detached by an edit for re-admission) is that channel's.
    internal const string WebStaged = "source_tool_execution_id IS NULL AND source_channel_event_id IS NULL";

    internal const string SourceKind = """
        source_tool_execution_id IS NULL
        OR (source_channel_event_id IS NULL AND native_source_attachment_id IS NULL)
        """;
}
