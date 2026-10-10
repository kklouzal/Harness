using System.Net.Sockets;

// Log-safe failure descriptions for background memory maintenance and curation.
// Persisted lastError values stay coarse categories; operators need the actual
// failing check. Messages are included only for exact exception types whose
// text is authored by Harness (fixed text plus labels, counts, indices, HTTP
// status codes or ids). Foreign/transport exceptions, general
// InvalidOperationException, remote-server errors, deferred-curation reasons and
// editorial issue text can quote model output, provider bodies, private paths or
// endpoint details, so they contribute only their type, issue codes or
// non-sensitive enum detail. Subclasses are not implied by a listed base type.
internal static class MaintenanceFailureDiagnostics
{
    internal const int MaxDiagnosticLength = 1_000;
    private const int MaxChainDepth = 4;

    private static readonly HashSet<Type> ProjectOwnedMessages =
    [
        typeof(ProviderProtocolException),
        typeof(ProviderUnavailableException),
        typeof(ProviderContextUnavailableException),
        typeof(ProviderContextDiagnosticException),
        typeof(ProviderPromptMeasurementTooLargeException),
        typeof(ProviderTextCompletionException),
        typeof(ProviderTransientCompletionException),
        typeof(ProviderFunctionSubmissionException),
        typeof(CuratorAdmissionException),
        typeof(CuratorProviderUnavailableException)
    ];

    internal static string Describe(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        var parts = new List<string>(MaxChainDepth);
        for (Exception? current = exception; current is not null && parts.Count < MaxChainDepth;
             current = current.InnerException)
            parts.Add(DescribeOne(current));
        return TextBounds.BoundDiagnostic(string.Join(" <- ", parts), MaxDiagnosticLength);
    }

    private static string DescribeOne(Exception exception)
    {
        var type = exception.GetType();
        return exception switch
        {
            WikiEditorialException editorial => $"{type.Name}: {string.Join(",",
                editorial.Issues.Take(8).Select(issue => issue.Code))}",
            HttpRequestException http => $"{type.Name}({http.HttpRequestError}"
                + (http.StatusCode is { } status ? $", HTTP {(int)status}" : "") + ")",
            SocketException socket => $"{type.Name}({socket.SocketErrorCode})",
            _ when ProjectOwnedMessages.Contains(type) => $"{type.Name}: {exception.Message}",
            _ => type.Name
        };
    }
}
