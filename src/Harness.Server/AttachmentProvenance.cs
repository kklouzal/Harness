// Active attachments and their derived physical-retirement receipts share this
// provenance invariant. A deleted channel event may leave its native ID intact.
internal static class AttachmentProvenance
{
    internal const string ChannelSource = """
        (source_channel_event_id IS NULL AND native_source_attachment_id IS NULL)
        OR (native_source_attachment_id IS NOT NULL
            AND char_length(native_source_attachment_id) BETWEEN 1 AND 500)
        """;

    internal const string SourceKind = """
        source_tool_execution_id IS NULL
        OR (source_channel_event_id IS NULL AND native_source_attachment_id IS NULL)
        """;
}
