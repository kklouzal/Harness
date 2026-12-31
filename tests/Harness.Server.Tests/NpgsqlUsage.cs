using System.Diagnostics;

namespace Harness.Server.Tests;

/// <summary>
/// The statements this test sends, from Npgsql's own tracing, for this test's trace only, so other tests running at once are not
/// counted.
/// </summary>
internal sealed class NpgsqlUsage : IDisposable
{
    private readonly Activity _root = new Activity("statement-count").Start();
    private readonly ActivityListener _listener;
    private readonly List<string> _operations = [];

    internal NpgsqlUsage()
    {
        var trace = _root.TraceId;
        _listener = new()
        {
            ShouldListenTo = source => source.Name == "Npgsql",
            Sample = (ref ActivityCreationOptions<ActivityContext> options) =>
                options.Parent.TraceId == trace ? ActivitySamplingResult.AllData : ActivitySamplingResult.None,
            ActivityStopped = activity =>
            {
                // Statements only: a physical connection open depends on what the shared pool holds.
                if (activity.TraceId != trace || activity.GetTagItem("db.query.text") is not string statement) return;
                lock (_operations) _operations.Add(statement);
            }
        };
        ActivitySource.AddActivityListener(_listener);
    }

    internal IReadOnlyList<string> Operations { get { lock (_operations) return [.. _operations]; } }

    public void Dispose()
    {
        _listener.Dispose();
        _root.Stop();
    }
}
