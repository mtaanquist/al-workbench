using System.Globalization;
using ALDevToolbox.Services.Configuration;
using ALDevToolbox.Services.Workers;

namespace ALDevToolbox.Services.ObjectExplorer.Projects;

/// <summary>
/// Keeps the Git LFS files project builds download, so the next build of the same
/// repository only downloads what changed. Every LFS download counts against the
/// repository owner's LFS bandwidth, and a repository that keeps its symbols in LFS
/// would otherwise download all of them on every build.
///
/// <para>
/// Each repository gets its own git-lfs object store under
/// <c>{AL_COMPILER_DIR}/lfs-cache/{repository id}</c>, on the <c>app-altool</c> volume,
/// handed to <c>git lfs pull</c> as <c>lfs.storage</c>. git-lfs then skips every object
/// already there. Stores are per repository, never shared, so a build only ever reads
/// objects its own repository's pointers led to before: a pointer naming an object from
/// another organisation's repository finds nothing. One pull per repository runs at a
/// time, and a store a pull is using is never evicted under it. When the cache grows past
/// <see cref="GitLfsCacheOptions.MaxBytes"/>, the stores used longest ago go first.
/// </para>
/// </summary>
public sealed class GitLfsCache
{
    /// <summary>Touched on every use; its time is the eviction order.</summary>
    internal const string LastUsedFile = "last-used";

    private readonly GitLfsCacheOptions _options;
    private readonly ILogger<GitLfsCache> _logger;
    private readonly KeyedGate<int> _pulls = new();
    private readonly InUseLeases<int> _inUse = new();

    public GitLfsCache(GitLfsCacheOptions options, ILogger<GitLfsCache> logger)
    {
        _options = options;
        _logger = logger;
    }

    /// <summary>
    /// The object store folder for <paramref name="repositoryId"/>, held for one pull: null
    /// when the cache is off or cannot be used, in which case git-lfs keeps the objects in
    /// the clone. Dispose the lease once the pull is done; the next pull of the same
    /// repository waits until then.
    /// </summary>
    public async Task<InUseLease<string>?> EnterAsync(int repositoryId, CancellationToken ct = default)
    {
        if (_options.MaxBytes <= 0) return null;

        var gate = await _pulls.EnterAsync(repositoryId, ct).ConfigureAwait(false);
        var store = StoreOf(repositoryId);
        var lease = _inUse.Hold(repositoryId, store);
        try
        {
            Directory.CreateDirectory(store);
            File.WriteAllText(Path.Combine(store, LastUsedFile), string.Empty);
            File.SetLastWriteTimeUtc(Path.Combine(store, LastUsedFile), DateTime.UtcNow);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Could not use the Git LFS cache for repository {RepositoryId}; this build downloads its LFS files into the clone.", repositoryId);
            lease.Dispose();
            gate.Dispose();
            return null;
        }

        return new InUseLease<string>(store, () =>
        {
            lease.Dispose();
            gate.Dispose();
            Evict();
        });
    }

    /// <summary>
    /// Deletes the stores used longest ago until the cache fits, skipping any store a pull
    /// holds. Best-effort: a build that already has its files must not fail over the tidy-up.
    /// </summary>
    internal void Evict()
    {
        try
        {
            EvictCore();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Could not tidy the Git LFS cache; trying again after the next build.");
        }
    }

    private void EvictCore()
    {
        if (!Directory.Exists(_options.Directory)) return;
        _inUse.Locked(isHeld =>
        {
            var stores = Directory.EnumerateDirectories(_options.Directory)
                .Select(path => (Path: path, Id: int.TryParse(System.IO.Path.GetFileName(path), NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : (int?)null))
                .Where(s => s.Id is not null)
                .Select(s => new
                {
                    s.Path,
                    Id = s.Id!.Value,
                    Bytes = SizeOf(s.Path),
                    LastUsed = File.GetLastWriteTimeUtc(System.IO.Path.Combine(s.Path, LastUsedFile)),
                })
                .ToList();

            var total = stores.Sum(s => s.Bytes);
            foreach (var store in stores.OrderBy(s => s.LastUsed))
            {
                if (total <= _options.MaxBytes) break;
                if (isHeld(store.Id)) continue;
                try
                {
                    Directory.Delete(store.Path, recursive: true);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _logger.LogWarning(ex, "Could not remove the Git LFS cache of repository {RepositoryId}.", store.Id);
                    continue;
                }
                total -= store.Bytes;
                _logger.LogInformation("Removed the Git LFS cache of repository {RepositoryId} ({Bytes} bytes) to stay within the cache size.", store.Id, store.Bytes);
            }
        });
    }

    private static long SizeOf(string directory) =>
        new DirectoryInfo(directory)
            .EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint })
            .Sum(f => f.Length);

    private string StoreOf(int repositoryId) =>
        Path.Combine(_options.Directory, repositoryId.ToString(CultureInfo.InvariantCulture));
}
