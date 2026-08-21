using System.Globalization;

internal sealed class SseBaselineIdGenerator
{
    private readonly object _gate = new();
    private readonly string _processEpoch;
    private long _counter;

    internal SseBaselineIdGenerator()
        : this(Guid.NewGuid())
    {
    }

    internal SseBaselineIdGenerator(Guid processEpoch)
    {
        _processEpoch = processEpoch.ToString("N");
    }

    internal string Next()
    {
        lock (_gate)
        {
            if (_counter == long.MaxValue)
                throw new InvalidOperationException("The process-local SSE baseline ID counter was exhausted.");

            _counter++;
            return $"v1.{_processEpoch}.{_counter.ToString(CultureInfo.InvariantCulture)}";
        }
    }
}
