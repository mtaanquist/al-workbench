using System.Collections.Concurrent;

namespace ALDevToolbox.Services.GitHub;

/// <summary>
/// Repositories whose Repositories-list row has to be read again because one of the
/// workbench's pull requests on them merged or closed while a check of the organisation
/// was running (#1942). The webhook worker cannot wait for that check: it is one drain
/// loop for every delivery, and the nightly pass holds the organisation's scan gate far
/// longer than a delivery should sit. So <see cref="RepositoryFilesService.RefreshAfterPullRequestClosedAsync"/>
/// parks the repository here and <see cref="DependencyDriftScheduler"/> reads it on its
/// next poll that finds the gate free.
///
/// <para>Waiting at all, rather than skipping, is deliberate: the running check may
/// have read the repository before the pull request closed and would write the open
/// pull request and the old file differences back. In memory only: a restart drops what
/// is parked, and the nightly check reads every repository anyway.</para>
/// </summary>
public sealed class DeferredRepositoryRechecks
{
    private readonly ConcurrentDictionary<(int OrganizationId, string Repository), Entry> _pending = new();

    /// <summary>One parked repository. <see cref="Ticket"/> tells two parkings of it apart.</summary>
    public sealed record Entry(AmbientOrganizationScope.OrganizationIdentity Identity, string Repository, Guid Ticket);

    /// <summary>
    /// Parks <paramref name="repository"/> for the organisation of <paramref name="identity"/>.
    /// Once per repository: parking it again replaces the entry, so a read already under way
    /// for the old one does not take the new one with it (see <see cref="Remove"/>).
    /// </summary>
    public void Add(AmbientOrganizationScope.OrganizationIdentity identity, string repository)
    {
        var key = repository.ToLowerInvariant();
        _pending[(identity.OrganizationId, key)] = new Entry(identity, key, Guid.NewGuid());
    }

    /// <summary>What is parked now. The order does not matter.</summary>
    public IReadOnlyList<Entry> Snapshot() => _pending.Values.ToList();

    /// <summary>
    /// Forgets <paramref name="entry"/> once it has been read again, or given up on - unless
    /// the repository was parked again since: that close may have come after the read.
    /// </summary>
    public void Remove(Entry entry) =>
        _pending.TryRemove(new KeyValuePair<(int, string), Entry>((entry.Identity.OrganizationId, entry.Repository), entry));

    /// <summary>How many are parked. For tests and the log.</summary>
    public int Count => _pending.Count;
}
