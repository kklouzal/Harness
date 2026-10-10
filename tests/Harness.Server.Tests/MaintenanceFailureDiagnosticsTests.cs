using System.Net;
using System.Net.Sockets;
using Xunit;

namespace Harness.Server.Tests;

public sealed class MaintenanceFailureDiagnosticsTests
{
    private const string Sensitive = "http://user:secret@192.0.2.10:8888/ provider-body MODEL-OUTPUT";

    [Fact]
    public void UnreachableProviderNamesTheOwnedCheckAndTransportCauseWithoutForeignText()
    {
        var failure = new ProviderContextDiagnosticException(
            "TensorFold context metadata or exact prompt counting was unavailable.",
            new HttpRequestException(HttpRequestError.ConnectionError, Sensitive,
                new SocketException((int)SocketError.ConnectionRefused)));

        var diagnostic = MaintenanceFailureDiagnostics.Describe(failure);

        Assert.Equal(
            "ProviderContextDiagnosticException: TensorFold context metadata or exact prompt counting was unavailable."
            + " <- HttpRequestException(ConnectionError) <- SocketException(ConnectionRefused)",
            diagnostic);
    }

    [Fact]
    public void ProjectOwnedProviderAndValidationMessagesAreIncluded()
    {
        Assert.Equal(
            "ProviderProtocolException: edits[1].evidenceMessageIds[0] is not an exact supplied message id.",
            MaintenanceFailureDiagnostics.Describe(new ProviderProtocolException(
                "edits[1].evidenceMessageIds[0] is not an exact supplied message id.")));
        Assert.Equal(
            "ProviderUnavailableException: TensorFold completion is unavailable. <- HttpRequestException(Unknown, HTTP 503)",
            MaintenanceFailureDiagnostics.Describe(new ProviderUnavailableException(
                "TensorFold completion is unavailable.",
                new HttpRequestException(Sensitive, null, HttpStatusCode.ServiceUnavailable))));
        Assert.StartsWith("ProviderTextCompletionException: Provider completion rejected: null_content;",
            MaintenanceFailureDiagnostics.Describe(new ProviderTextCompletionException(
                "null_content", HarnessFinishReason.OutputLimit, null)));
    }

    [Fact]
    public void ModelAuthoredOrRemoteTextIsReducedToTypesAndCodes()
    {
        var deferred = new MemoryCurationDeferredException("No requests or pages were changed: " + Sensitive);
        var editorial = new WikiEditorialException(
            [new WikiLintIssue("wiki_missing_link", "private/" + Sensitive, "Title " + Sensitive, true)]);
        var remote = new CodexAppServerRemoteException(-32000, Sensitive);
        var general = new InvalidOperationException(Sensitive);
        var unexpectedSubclass = new WikiEmbeddingCorruptionException([]);

        Assert.Equal("MemoryCurationDeferredException", MaintenanceFailureDiagnostics.Describe(deferred));
        Assert.Equal("WikiEditorialException: wiki_missing_link", MaintenanceFailureDiagnostics.Describe(editorial));
        Assert.Equal("CodexAppServerRemoteException", MaintenanceFailureDiagnostics.Describe(remote));
        Assert.Equal("InvalidOperationException", MaintenanceFailureDiagnostics.Describe(general));
        Assert.Equal("WikiEmbeddingCorruptionException", MaintenanceFailureDiagnostics.Describe(unexpectedSubclass));
        Assert.Equal("ProviderUnavailableException: Configured memory maintenance provider was unavailable. <- JsonException",
            MaintenanceFailureDiagnostics.Describe(new ProviderUnavailableException(
                "Configured memory maintenance provider was unavailable.",
                new System.Text.Json.JsonException(Sensitive))));
    }

    [Fact]
    public void DescriptionIsBoundedPersistableAndFollowsAShortCauseChain()
    {
        Exception failure = new ProviderProtocolException(new string('x', 4_000) + "\0");
        for (var depth = 0; depth < 6; depth++)
            failure = new ProviderUnavailableException("Wrapper " + depth + ".", failure);

        var diagnostic = MaintenanceFailureDiagnostics.Describe(failure);

        Assert.True(diagnostic.Length <= MaintenanceFailureDiagnostics.MaxDiagnosticLength);
        Assert.True(TextBounds.IsPersistable(diagnostic));
        Assert.Equal(3, diagnostic.Split(" <- ").Length - 1);
        Assert.DoesNotContain("xxxx", diagnostic, StringComparison.Ordinal);
    }
}
