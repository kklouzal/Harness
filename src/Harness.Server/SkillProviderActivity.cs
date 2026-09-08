// Maintenance never reserves a foreground slot. A dispatched request cannot be
// preempted; this gate only prevents new learning calls during known foreground work.
internal sealed class SkillProviderActivity
{
    private readonly object gate = new();
    private readonly Dictionary<string, int> foreground = new(StringComparer.Ordinal);
    private readonly HashSet<string> learning = new(StringComparer.Ordinal);
    private static string Key(ProviderConfig provider) => provider.BaseUrl?.GetLeftPart(UriPartial.Authority)
        ?? provider.Type;

    internal IDisposable BeginForeground(ProviderConfig provider)
    {
        var key = Key(provider);
        lock (gate) foreground[key] = foreground.GetValueOrDefault(key) + 1;
        return new Release(() => { lock (gate) { if (--foreground[key] == 0) foreground.Remove(key); } });
    }

    internal IDisposable? TryBeginLearning(ProviderConfig provider)
    {
        var key = Key(provider);
        lock (gate)
        {
            if (foreground.ContainsKey(key) || !learning.Add(key)) return null;
        }
        return new Release(() => { lock (gate) learning.Remove(key); });
    }

    internal bool CanDispatchLearning(ProviderConfig provider)
    {
        var key = Key(provider);
        lock (gate) return learning.Contains(key) && !foreground.ContainsKey(key);
    }

    private sealed class Release(Action release) : IDisposable
    {
        private Action? callback = release;
        public void Dispose() => Interlocked.Exchange(ref callback, null)?.Invoke();
    }
}
