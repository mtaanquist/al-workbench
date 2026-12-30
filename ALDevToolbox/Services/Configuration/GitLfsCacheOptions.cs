namespace ALDevToolbox.Services.Configuration;

/// <summary>
/// Where project builds keep the Git LFS files they download, and how much disk that may
/// take. Read once at startup, in the <see cref="BcArtifactCacheOptions"/> style. See
/// <see cref="ALDevToolbox.Services.ObjectExplorer.Projects.GitLfsCache"/>.
/// </summary>
public sealed record GitLfsCacheOptions
{
    /// <summary>The cache size when <c>GIT_LFS_CACHE_GB</c> is not set.</summary>
    public const int DefaultGigabytes = 10;

    /// <summary>
    /// An <c>lfs-cache</c> folder inside the compiler's install root, so it rides on the
    /// <c>app-altool</c> volume (<c>AL_COMPILER_DIR</c>) beside the artifact cache.
    /// </summary>
    public string Directory { get; init; } = CacheUnder(new AlCompilerOptions().InstallDirectory);

    /// <summary>The most the cache holds before it drops the repositories built longest ago. Zero turns it off. <c>GIT_LFS_CACHE_GB</c>.</summary>
    public long MaxBytes { get; init; } = DefaultGigabytes * Gigabyte;

    private const long Gigabyte = 1024L * 1024 * 1024;

    public static GitLfsCacheOptions FromConfiguration(IConfiguration configuration) => new()
    {
        Directory = CacheUnder(AlCompilerOptions.FromConfiguration(configuration).InstallDirectory),
        MaxBytes = Gigabytes(configuration["GIT_LFS_CACHE_GB"]) * Gigabyte,
    };

    /// <summary>A whole number of gigabytes from the setting; blank or unreadable means the default, below zero means off.</summary>
    internal static long Gigabytes(string? raw) =>
        long.TryParse(raw, out var n) ? Math.Max(n, 0) : DefaultGigabytes;

    private static string CacheUnder(string compilerInstallDirectory) =>
        Path.Combine(compilerInstallDirectory, "lfs-cache");
}
