using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

/// <summary>What every connection of the server gets (DatabaseConnections).</summary>
public sealed class DatabaseConnectionsTests
{
    private const string Plain = "Host=db.invalid;Database=harness;Username=harness";

    [Fact]
    public void AnOrdinaryConnectionStringGetsTheDefaults()
    {
        var resolved = new NpgsqlConnectionStringBuilder(DatabaseConnections.Resolve(Plain, null));
        Assert.False(resolved.NoResetOnClose);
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
            Plain + ";Max Auto Prepare=0;Maximum Pool Size=20;Options=-c jit=on -c statement_timeout=9s", "tests"));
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
}
