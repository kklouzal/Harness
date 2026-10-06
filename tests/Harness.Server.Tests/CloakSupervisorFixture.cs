using System.Diagnostics;
using Xunit;

namespace Harness.Server.Tests;

// One explicit fixture-owned native build per lifecycle class; no production
// process, socket, model or container is touched. Linux/GCC are declared gates.
public sealed class CloakSupervisorFixture : IAsyncLifetime
{
    private readonly string _directory = Directory.CreateTempSubdirectory("harness-cloak-supervisor-fixture-").FullName;
    public string ExecutablePath => Path.Combine(_directory, "harness-cloak-supervisor");

    public async ValueTask InitializeAsync()
    {
        var repository = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../"));
        var start = new ProcessStartInfo("gcc")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var argument in new[] { "-O2", "-Wall", "-Wextra", "-Werror", "-o", ExecutablePath,
                     Path.Combine(repository, "src/Harness.CloakAdapter/supervisor.c") }) start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Cloak fixture compiler could not start.");
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try { await process.WaitForExitAsync(deadline.Token); }
        catch
        {
            process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
            await Task.WhenAll(output, error);
            throw;
        }
        await Task.WhenAll(output, error);
        Assert.True(process.ExitCode == 0, $"Cloak native fixture build failed: {await output}\n{await error}");
    }

    public ValueTask DisposeAsync()
    {
        File.Delete(ExecutablePath);
        Directory.Delete(_directory);
        return ValueTask.CompletedTask;
    }
}
