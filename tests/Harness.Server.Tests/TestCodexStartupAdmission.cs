namespace Harness.Server.Tests;

internal sealed class TestCodexStartupAdmission : ICodexStartupAdmission
{
    public Task AdmitAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
}
