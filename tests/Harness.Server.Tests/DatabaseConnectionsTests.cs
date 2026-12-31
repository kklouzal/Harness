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
        Assert.Equal(0, resolved.MaxAutoPrepare);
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
            Plain + ";Max Auto Prepare=20;Maximum Pool Size=20;Options=-c jit=on -c statement_timeout=9s", "tests"));
        Assert.Equal(20, resolved.MaxAutoPrepare);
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

    // With Npgsql 10.0.4's automatic preparation, an error between a statement's parsing and its description (its values cannot be
    // bound, a table may not be read) in the very use that prepares it makes every later use on that connection fail with
    // "Received unexpected backend message DataRow".
    [PostgreSqlFact]
    public async Task AStatementWhoseValuesWereRefusedWorksAgainOnTheSameConnection()
    {
        var token = TestContext.Current.CancellationToken;
        await using var connection = new NpgsqlConnection(DatabaseConnections.Resolve(PostgreSqlFactAttribute.ConnectionString!, null));
        await connection.OpenAsync(token);
        // Refused at a different use each time, for the use that prepares a statement is a setting.
        for (var refused = 1; refused <= 6; refused++)
        {
            for (var use = 1; use < refused; use++) Assert.Equal(20 + refused, await DivideAsync(refused, 5));
            Assert.Equal(PostgresErrorCodes.DivisionByZero, (await Assert.ThrowsAsync<PostgresException>(() => DivideAsync(refused, 0))).SqlState);
            for (var use = 0; use < 6; use++) Assert.Equal(20 + refused, await DivideAsync(refused, 5));
        }

        async Task<int> DivideAsync(int text, int divisor)
        {
            await using var command = new NpgsqlCommand($"SELECT 100/@divisor + {text}", connection);
            command.Parameters.AddWithValue("divisor", divisor);
            return (int)(await command.ExecuteScalarAsync(token))!;
        }
    }
}
