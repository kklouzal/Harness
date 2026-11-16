using System.Buffers;
using System.Text;

internal sealed record AttachmentIndexSource(
    string FileName,
    string Kind,
    string? MediaType,
    long ByteLength,
    string Sha256,
    byte[]? TextPrefix,
    bool TextPrefixTruncated)
{
    internal static AttachmentIndexSource Read(System.Data.Common.DbDataReader reader, int offset = 0) => new(
        reader.GetString(offset), reader.GetString(offset + 1),
        reader.IsDBNull(offset + 2) ? null : reader.GetString(offset + 2),
        reader.GetInt64(offset + 3), reader.GetString(offset + 4),
        reader.IsDBNull(offset + 5) ? null : reader.GetFieldValue<byte[]>(offset + 5),
        reader.GetBoolean(offset + 6));
}

/// <summary>
/// Builds the provider-neutral text that represents a durable message in the
/// semantic index. Binary formats contribute trustworthy metadata; formats
/// that are unambiguously textual may also contribute a bounded UTF-8 prefix.
/// </summary>
internal static class AttachmentIndexProjection
{
    // Bump whenever the durable message-to-index representation changes in a
    // way that requires existing dream receipts to observe the new evidence.
    internal const int Version = 3;
    internal const int MaxTextBytesPerAttachment = 128 * 1024;
    internal const int MaxExtractedTextBytes = 256 * 1024;
    internal const int MaxProjectionBytes = 1024 * 1024;
    internal const string TruncationMarker = "\n[attachment text truncated]";
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    // maxTextBytesPerAttachment below MaxTextBytesPerAttachment bounds each attachment's text further (Dream pages:
    // DreamSizing.AttachmentTextBytes); a cut text ends with the truncation marker.
    internal static string Build(string messageContent, IReadOnlyList<AttachmentIndexSource> attachments,
        int maxTextBytesPerAttachment = MaxTextBytesPerAttachment)
    {
        if (attachments.Count == 0) return messageContent;

        var builder = new StringBuilder(messageContent.Length + 512);
        builder.Append(messageContent);
        builder.Append("\n\n[Attachments]");
        var remainingExtractedBytes = MaxExtractedTextBytes;

        foreach (var attachment in attachments)
        {
            builder.Append("\n- name: ").Append(SanitizeInline(attachment.FileName));
            builder.Append("\n  kind: ").Append(attachment.Kind);
            builder.Append("\n  media type: ").Append(attachment.MediaType ?? "unknown");
            builder.Append("\n  size: ").Append(attachment.ByteLength).Append(" bytes");
            builder.Append("\n  sha256: ").Append(attachment.Sha256);

            if (attachment.TextPrefix is not { Length: > 0 } prefix || remainingExtractedBytes <= 0)
                continue;

            if (!TryDecodePrefix(prefix, attachment.TextPrefixTruncated, out var decoded))
                continue;

            decoded = SanitizeText(decoded.TrimStart('\uFEFF'));
            if (string.IsNullOrWhiteSpace(decoded)) continue;
            var allowed = Math.Min(remainingExtractedBytes, Math.Min(maxTextBytesPerAttachment, MaxTextBytesPerAttachment));
            var bounded = TruncateUtf8(decoded, allowed, out var projectionTruncated);
            remainingExtractedBytes -= StrictUtf8.GetByteCount(bounded);
            builder.Append("\n  text:\n").Append(bounded);
            if (attachment.TextPrefixTruncated || projectionTruncated)
                builder.Append(TruncationMarker);
        }

        return TruncateUtf8(builder.ToString(), MaxProjectionBytes, out _);
    }

    private static string SanitizeInline(string value) =>
        string.Concat(value.Select(character => char.IsControl(character) ? ' ' : character));

    private static bool TryDecodePrefix(byte[] prefix, bool truncated, out string decoded)
    {
        // A byte-bounded database prefix may end in the middle of one UTF-8 rune.
        // Only that incomplete tail is recoverable; any earlier invalid sequence
        // means the declared textual media type was untrustworthy.
        try
        {
            decoded = StrictUtf8.GetString(prefix);
            return true;
        }
        catch (DecoderFallbackException exception) when (truncated
            && exception.Index >= 0 && exception.Index < prefix.Length
            && Rune.DecodeFromUtf8(prefix.AsSpan(exception.Index), out _, out _)
                == OperationStatus.NeedMoreData)
        {
            decoded = StrictUtf8.GetString(prefix, 0, exception.Index);
            return true;
        }
        catch (DecoderFallbackException) { }
        decoded = string.Empty;
        return false;
    }

    private static string SanitizeText(string value)
    {
        var builder = new StringBuilder(value.Length);
        foreach (var character in value)
        {
            if (character is '\r' or '\n' or '\t' || !char.IsControl(character))
                builder.Append(character);
            else
                builder.Append(' ');
        }
        return builder.ToString();
    }

    private static string TruncateUtf8(string value, int maximumBytes, out bool truncated)
    {
        if (StrictUtf8.GetByteCount(value) <= maximumBytes)
        {
            truncated = false;
            return value;
        }

        var length = 0;
        var bytes = 0;
        foreach (var rune in value.EnumerateRunes())
        {
            if (rune.Utf8SequenceLength > maximumBytes - bytes) break;
            bytes += rune.Utf8SequenceLength;
            length += rune.Utf16SequenceLength;
        }
        truncated = true;
        return value[..length];
    }
}
