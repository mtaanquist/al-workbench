using ALDevToolbox.Domain.Entities;

namespace ALDevToolbox.Services.Activity;

/// <summary>One person's uses of one area on one UTC day, as counted since the last write.</summary>
public readonly record struct ActivityKey(
    int OrganizationId, int UserId, DateOnly Day, ActivityChannel Channel, string Area);

/// <summary>A counted key with its total and newest use.</summary>
public readonly record struct ActivityCount(ActivityKey Key, long Count, DateTime LastAt);

/// <summary>
/// The in-memory tally between the two places that count a use (the page middleware
/// and the MCP call filter) and <see cref="ActivityWriter"/>, which adds it to the
/// database every half minute. Counting a page costs a dictionary update under a lock,
/// never a query.
///
/// <para>
/// Bounded by distinct keys rather than uses: a key is one person, day, channel and
/// area, so even a busy site holds a few thousand. Past <see cref="MaxKeys"/> (the
/// database has been unreachable for a long time) new keys are dropped and counted;
/// uses of keys already held still add up. A crash loses at most the last half minute.
/// </para>
/// </summary>
public sealed class ActivityBuffer
{
    public const int MaxKeys = 50_000;

    private readonly TimeProvider _clock;
    private readonly object _gate = new();
    private Dictionary<ActivityKey, (long Count, DateTime LastAt)> _pending = new();
    private long _dropped;

    public ActivityBuffer(TimeProvider clock)
    {
        _clock = clock;
    }

    /// <summary>Uses not stored because the tally was full, since the app started.</summary>
    public long Dropped => Interlocked.Read(ref _dropped);

    /// <summary>Distinct keys waiting to be written.</summary>
    public int Pending
    {
        get { lock (_gate) return _pending.Count; }
    }

    /// <summary>Counts one use. Ignores an area that is blank or longer than the column.</summary>
    public void Record(int organizationId, int userId, ActivityChannel channel, string area)
    {
        if (organizationId <= 0 || userId <= 0) return;
        if (string.IsNullOrEmpty(area) || area.Length > ActivityAreas.MaxLength) return;
        var now = _clock.GetUtcNow().UtcDateTime;
        var key = new ActivityKey(organizationId, userId, DateOnly.FromDateTime(now), channel, area);
        lock (_gate)
        {
            Add(key, 1, now);
        }
    }

    /// <summary>Takes everything counted so far, leaving the tally empty.</summary>
    public List<ActivityCount> TakeAll()
    {
        Dictionary<ActivityKey, (long Count, DateTime LastAt)> taken;
        lock (_gate)
        {
            if (_pending.Count == 0) return new List<ActivityCount>();
            taken = _pending;
            _pending = new Dictionary<ActivityKey, (long Count, DateTime LastAt)>();
        }
        return taken.Select(p => new ActivityCount(p.Key, p.Value.Count, p.Value.LastAt)).ToList();
    }

    /// <summary>Puts back counts whose write failed, so the next write carries them.</summary>
    public void Return(IEnumerable<ActivityCount> counts)
    {
        lock (_gate)
        {
            foreach (var c in counts) Add(c.Key, c.Count, c.LastAt);
        }
    }

    private void Add(ActivityKey key, long count, DateTime at)
    {
        if (_pending.TryGetValue(key, out var held))
        {
            _pending[key] = (held.Count + count, at > held.LastAt ? at : held.LastAt);
        }
        else if (_pending.Count < MaxKeys)
        {
            _pending[key] = (count, at);
        }
        else
        {
            Interlocked.Add(ref _dropped, count);
        }
    }
}
