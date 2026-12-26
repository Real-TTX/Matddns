using System.Collections.Concurrent;

namespace Matddns.Services;

/// <summary>When a source was last asked and what went wrong (null = it answered).</summary>
public sealed record SourceAttempt(DateTime LastTry, string? LastError);

/// <summary>
/// How the last question to each source ended, in memory only. An entry keeps its own error, but a source that never answered has no entry yet: without this
/// the pages could only call it "Pending". It is not saved and not part of any API; after a restart the first pass fills it again.
/// </summary>
public sealed class SourceAttempts(LiveFeed? live = null)
{
    private readonly ConcurrentDictionary<string, SourceAttempt> _attempts = new();
    private readonly ConcurrentDictionary<string, bool> _asked = new();

    /// <summary>The last attempt of a source, or null when it was not asked yet.</summary>
    public SourceAttempt? Of(string sourceId) => _attempts.GetValueOrDefault(sourceId);

    /// <summary>The source did not answer. True when that is news: it answered before, or it says something else now.</summary>
    public bool Failed(string sourceId, string error)
    {
        var isNew = Of(sourceId)?.LastError != error;
        _attempts[sourceId] = new SourceAttempt(DateTime.UtcNow, error);
        if (isNew) live?.PublishState();
        return isNew;
    }

    /// <summary>The source answered. True when it had failed before.</summary>
    public bool Answered(string sourceId)
    {
        var wasFailing = Of(sourceId)?.LastError != null;
        _attempts[sourceId] = new SourceAttempt(DateTime.UtcNow, null);
        if (wasFailing) live?.PublishState();
        return wasFailing;
    }

    /// <summary>Somebody wants the source asked in the next pass ("Check now", new credentials). One without entries would wait for its interval otherwise.</summary>
    public void AskAgain(string sourceId) => _asked[sourceId] = true;

    /// <summary>Whether <see cref="AskAgain"/> was called since the last time (it counts once).</summary>
    public bool TakeAsked(string sourceId) => _asked.TryRemove(sourceId, out _);

    /// <summary>Forgets the sources that no longer exist.</summary>
    public void Keep(IEnumerable<string> sourceIds)
    {
        foreach (var gone in _attempts.Keys.Union(_asked.Keys).Except(sourceIds))
        {
            _attempts.TryRemove(gone, out _);
            _asked.TryRemove(gone, out _);
        }
    }
}
