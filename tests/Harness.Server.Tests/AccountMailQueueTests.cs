using Microsoft.Extensions.Configuration;
using Xunit;

namespace Harness.Server.Tests;

public sealed class AccountMailQueueTests
{
    // Nothing else tells an operator that recovery mail is being lost: the request that queued it answers the same either way.
    [Fact]
    public void AMessageThatDoesNotFitTheQueueIsLogged()
    {
        var log = new TensorFoldServerStatsTests.RecordingLogger<AccountMailService>();
        using var mail = new AccountMailService(new ConfigurationBuilder().Build(), null!, null!, log);
        for (var message = 0; message < 64; message++) mail.QueuePasswordReset("person@example.test", "capability");
        Assert.Empty(log.Entries);
        mail.QueuePasswordReset("person@example.test", "capability");
        Assert.Contains("dropped", Assert.Single(log.Entries).Message, StringComparison.Ordinal);
    }
}
