using System.Globalization;
using System.Security.Cryptography;
using System.Text;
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
/// <c>{AL_COMPILER_DIR}/lfs-cache/{repository id}-{address hash}</c>, on the <c>app-altool</c> volume,
/// handed to <c>git lfs pull</c> as <c>lfs.storage</c>. git-lfs then skips every object
/// already there. Stores are per repository and address, never shared, so a build only
/// ever reads objects its own repository's pointers led to before: a pointer naming an
/// object from another repository finds nothing, and neither does one from a repository
/// whose address was changed to point somewhere else. One pull per repository runs at a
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
    private readonly KeyedGate<string> _pulls = new();
    private readonly InUseLeases<string> _inUse = new(StringComparer.Ordinal);

    public GitLfsCache(GitLfsCacheOptions options, ILogger<GitLfsCache> logger)
    {
        _options = options;
        _logger = logger;
    }

    /// <summary>
    /// The object store folder for <paramref name="repositoryId"/> at <paramref name="repositoryUrl"/>, held for one pull: null
    /// when the cache is off or cannot be used, in which case git-lfs keeps the objects in
    /// the clone. Dispose the lease once the pull is done; the next pull of the same
    /// repository waits until then.
    /// </summary>
    public async Task<InUseLease<string>?> EnterAsync(int repositoryId, string repositoryUrl, CancellationToken ct = default)
    {
        if (_options.MaxBytes <= 0) return null;

        var key = KeyOf(repositoryId, repositoryUrl);
        var gate = await _pulls.EnterAsync(key, ct).ConfigureAwait(false);
        var store = Path.Combine(_options.Directory, key);
        var lease = _inUse.Hold(key, store);
        try
        {
            Directory.CreateDirectory(store);
            File.WriteAllText(Path.Combine(store, LastUsedFile), string.Empty);
        }
        catch (Exception ex)
        {
            lease.Dispose();
            gate.Dispose();
            if (ex is not (IOException or UnauthorizedAccessException)) throw;
            _logger.LogWarning(ex, "Could not use the Git LFS cache for repository {RepositoryId}; this build downloads its LFS files into the clone.", repositoryId);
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
        // Measured outside the lock: walking gigabytes of objects must not hold up a pull
        // taking its store. A store that grows meanwhile is caught next time.
        var stores = Directory.EnumerateDirectories(_options.Directory)
            .Select(path => new
            {
                Path = path,
                Key = System.IO.Path.GetFileName(path),
                Bytes = SizeOf(path),
                LastUsed = File.GetLastWriteTimeUtc(System.IO.Path.Combine(path, LastUsedFile)),
            })
            .ToList();
        var total = stores.Sum(s => s.Bytes);
        if (total <= _options.MaxBytes) return;

        _inUse.Locked(isHeld =>
        {
            foreach (var store in stores.OrderBy(s => s.LastUsed))
            {
                if (total <= _options.MaxBytes) break;
                if (isHeld(store.Key)) continue;
                try
                {
                    Directory.Delete(store.Path, recursive: true);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _logger.LogWarning(ex, "Could not remove the Git LFS cache {Store}.", store.Key);
                    continue;
                }
                total -= store.Bytes;
                _logger.LogInformation("Removed the Git LFS cache {Store} ({Bytes} bytes) to stay within the cache size.", store.Key, store.Bytes);
            }
        });
    }

    // A file git-lfs adds or removes mid-walk is skipped rather than failing the pass.
    private static long SizeOf(string directory)
    {
        long bytes = 0;
        foreach (var file in new DirectoryInfo(directory).EnumerateFiles("*",
                     new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint }))
        {
            try { bytes += file.Length; }
            catch (FileNotFoundException) { }
        }
        return bytes;
    }

    /// <summary>The store's folder name: the repository's id, and a hash of its address so a changed address starts empty.</summary>
    internal static string KeyOf(int repositoryId, string repositoryUrl) =>
        repositoryId.ToString(CultureInfo.InvariantCulture) + "-"
        + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(repositoryUrl.Trim())))[..16];
}
