using System.Collections;
using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed partial class ChannelManagementPostgreSqlTests
{
    private sealed record VoiceRuntimeObservation(string? Warning, string Version, DateTime UpdatedAt);

    private static async Task<VoiceRuntimeObservation> ReadVoiceRuntimeObservationAsync(
        NpgsqlConnection connection, Guid account)
    {
        await using var command = new NpgsqlCommand("""
            SELECT last_error,xmin::text,updated_at FROM channel_account_runtime WHERE account_id=@id;
            """, connection);
        command.Parameters.AddWithValue("id", account);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        return new(reader.IsDBNull(0) ? null : reader.GetString(0), reader.GetString(1), reader.GetDateTime(2));
    }

    // Seed only the observation method's exact current-context identity. No
    // process is launched, and no managed-lifetime admission is bypassed. Remove
    // this inert record before factory disposal could inspect native owners.
    private sealed class VoiceIngressObservationRegistration : IDisposable
    {
        private readonly IDictionary _running;
        private readonly Guid _account;

        internal VoiceIngressObservationRegistration(CloakRuntimeHost host, ChannelAccountContext account)
        {
            var type = typeof(CloakRuntimeHost);
            var field = Assert.IsAssignableFrom<FieldInfo>(type.GetField("_running", BindingFlags.Instance | BindingFlags.NonPublic));
            _running = Assert.IsAssignableFrom<IDictionary>(field.GetValue(host));
            var record = Assert.IsAssignableFrom<Type>(type.GetNestedType("RunningAccount", BindingFlags.NonPublic));
            var value = Activator.CreateInstance(record, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                binder: null, args: [account.Id, 1L, null, account, true, false], culture: null);
            Assert.NotNull(value);
            _account = account.Id;
            _running.Add(_account, value);
        }

        public void Dispose() => _running.Remove(_account);
    }

    /// <summary>One of ChannelManagementPostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class CloakVoiceIngressWarningPostgreSqlCases
    {
        [PostgreSqlFact]
        public async Task SuccessfulVoiceIngressPersistsOnlyWarningClearAndRetriesAFailedClear()
        {
            await WithVoiceNameFixtureAsync(async fixture =>
            {
                var connectionString = PostgreSqlFactAttribute.ConnectionString!;
                await using var connection = new NpgsqlConnection(connectionString);
                await connection.OpenAsync();
                var account = await UseCloakContextAccountAsync(connection, fixture.AccountId);
                var host = fixture.Services.GetRequiredService<CloakRuntimeHost>();
                using var registration = new VoiceIngressObservationRegistration(host, account);
                await CloakRuntimeHost.WriteStatusAsync(connectionString, account,
                    "ready", "test-bot", "Test Bot", null, default);
                var initial = await ReadVoiceRuntimeObservationAsync(connection, account.Id);

                await host.ReportVoiceIngressAsync(account, succeeded: true);
                Assert.Equal(initial, await ReadVoiceRuntimeObservationAsync(connection, account.Id));
                await host.ReportVoiceIngressAsync(account, succeeded: false);
                var failed = await ReadVoiceRuntimeObservationAsync(connection, account.Id);
                Assert.Contains("could not complete transcription", failed.Warning);

                var schema = $"voice_warning_{Guid.NewGuid():N}";
                var trigger = $"reject_warning_{Guid.NewGuid():N}";
                Exception? primary = null;
                try
                {
                    await using (var install = new NpgsqlCommand($"""
                        CREATE SCHEMA "{schema}";
                        CREATE FUNCTION "{schema}".reject_warning() RETURNS trigger LANGUAGE plpgsql AS $body$
                        BEGIN RAISE EXCEPTION 'Injected voice warning persistence failure'; END;
                        $body$;
                        CREATE TRIGGER "{trigger}" BEFORE UPDATE ON channel_account_runtime
                        FOR EACH ROW WHEN (NEW.account_id='{account.Id:D}'::uuid)
                        EXECUTE FUNCTION "{schema}".reject_warning();
                        """, connection))
                        await install.ExecuteNonQueryAsync();

                    var error = await Assert.ThrowsAsync<PostgresException>(() =>
                        host.ReportVoiceIngressAsync(account, succeeded: true));
                    Assert.Equal(PostgresErrorCodes.RaiseException, error.SqlState);
                    Assert.Equal(failed, await ReadVoiceRuntimeObservationAsync(connection, account.Id));
                }
                catch (Exception exception) { primary = exception; throw; }
                finally
                {
                    try
                    {
                        await using var cleanup = new NpgsqlCommand($"""
                            DROP TRIGGER IF EXISTS "{trigger}" ON channel_account_runtime;
                            DROP SCHEMA IF EXISTS "{schema}" CASCADE;
                            """, connection);
                        await cleanup.ExecuteNonQueryAsync();
                    }
                    catch (Exception cleanup) when (primary is not null)
                    { throw new AggregateException("Voice warning persistence test and trigger cleanup failed.", primary, cleanup); }
                }

                await host.ReportVoiceIngressAsync(account, succeeded: true);
                var cleared = await ReadVoiceRuntimeObservationAsync(connection, account.Id);
                Assert.Null(cleared.Warning);
                Assert.NotEqual(failed.Version, cleared.Version);
                await host.ReportVoiceIngressAsync(account, succeeded: true);
                Assert.Equal(cleared, await ReadVoiceRuntimeObservationAsync(connection, account.Id));

                // A replacement account-context object cannot clear this runtime's warning.
                await host.ReportVoiceIngressAsync(account, succeeded: false);
                var warning = await ReadVoiceRuntimeObservationAsync(connection, account.Id);
                await host.ReportVoiceIngressAsync(account with { }, succeeded: true);
                Assert.Equal(warning, await ReadVoiceRuntimeObservationAsync(connection, account.Id));
                await host.ReportVoiceIngressAsync(account, succeeded: true);
                Assert.Null((await ReadVoiceRuntimeObservationAsync(connection, account.Id)).Warning);
            });
        }
    }
}
