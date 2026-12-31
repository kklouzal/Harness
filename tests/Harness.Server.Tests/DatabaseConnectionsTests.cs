using System.Text.RegularExpressions;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

/// <summary>What every connection of the server gets, and the rule that lets it skip the reset (DatabaseConnections).</summary>
public sealed partial class DatabaseConnectionsTests
{
    private const string Plain = "Host=db.invalid;Database=harness;Username=harness";

    [Fact]
    public void AnOrdinaryConnectionStringGetsTheDefaults()
    {
        var resolved = new NpgsqlConnectionStringBuilder(DatabaseConnections.Resolve(Plain, null));
        Assert.True(resolved.NoResetOnClose);
        Assert.Equal(128, resolved.MaxAutoPrepare);
        Assert.Equal(3, resolved.AutoPrepareMinUsages);
        Assert.Equal(90, resolved.MaxPoolSize);
        Assert.Equal("-c jit=off -c random_page_cost=1.1", resolved.Options);
        Assert.Equal("db.invalid", resolved.Host);
        Assert.Equal("-c jit=off -c random_page_cost=1.1 -c role=tests",
            new NpgsqlConnectionStringBuilder(DatabaseConnections.Resolve(Plain, "tests")).Options);
    }

    [Fact]
    public void WhatTheOperatorWroteWins()
    {
        var resolved = new NpgsqlConnectionStringBuilder(DatabaseConnections.Resolve(
            Plain + ";No Reset On Close=false;Max Auto Prepare=0;Maximum Pool Size=20;Options=-c jit=on -c statement_timeout=9s", "tests"));
        Assert.False(resolved.NoResetOnClose);
        Assert.Equal(0, resolved.MaxAutoPrepare);
        Assert.Equal(20, resolved.MaxPoolSize);
        // PostgreSQL takes the last value of a setting that is given twice.
        Assert.Equal("-c jit=off -c random_page_cost=1.1 -c jit=on -c statement_timeout=9s", resolved.Options);
    }

    [PostgreSqlFact]
    public async Task TheServerHonoursTheSettingsAndTheOperatorsComeLast()
    {
        var token = TestContext.Current.CancellationToken;
        var shared = new NpgsqlConnectionStringBuilder(PostgreSqlFactAttribute.ConnectionString!) { Pooling = false }.ConnectionString;
        Assert.Equal("off,1.1", await ReadAsync(DatabaseConnections.Resolve(shared, null)));
        Assert.Equal("on,1.1", await ReadAsync(DatabaseConnections.Resolve(shared + ";Options=-c jit=on", null)));

        async Task<string> ReadAsync(string connectionString)
        {
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync(token);
            await using var command = new NpgsqlCommand("SELECT current_setting('jit') || ',' || current_setting('random_page_cost')", connection);
            return (string)(await command.ExecuteScalarAsync(token))!;
        }
    }

    // A pooled connection is handed on as it was returned, so nothing may outlive the transaction that set it: no owner, role,
    // setting, session lock or subscription. The migration runs in a process of its own and drops its tables at its commit.
    [Fact]
    public void NoServerCodeLeavesSessionStateOnAPooledConnection()
    {
        var root = Path.Combine(DeploymentConfigurationTests.RepositoryRoot, "src/Harness.Server");
        var found = Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories)
            .Where(path => !path.Contains("/obj/", StringComparison.Ordinal) && !path.Contains("/bin/", StringComparison.Ordinal))
            .Where(path => SessionState().IsMatch(File.ReadAllText(path)))
            .Select(path => Path.GetFileName(path)).ToArray();
        // Its connection is not pooled.
        Assert.Equal(["CommittedNoticeListener.cs"], found);
        Assert.Contains("Pooling=false", File.ReadAllText(Path.Combine(root, "CommittedNoticeListener.cs")), StringComparison.Ordinal);
    }

    [GeneratedRegex(@"set_config\([^)]*,\s*(false|FALSE)\s*\)|\bSET\s+(SESSION|ROLE)\b|""SET\s+(?!LOCAL|TRANSACTION)|\bpg_(try_)?advisory_lock|\bLISTEN\s|\bCREATE\s+TEMP(ORARY)?\s+TABLE\b(?![^;]*ON COMMIT DROP)|\bWITH HOLD\b")]
    private static partial Regex SessionState();
}
