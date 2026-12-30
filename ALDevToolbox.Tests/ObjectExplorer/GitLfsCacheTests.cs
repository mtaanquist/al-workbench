using ALDevToolbox.Services.Configuration;
using ALDevToolbox.Services.ObjectExplorer.Projects;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;

namespace ALDevToolbox.Tests.ObjectExplorer;

/// <summary>
/// The Git LFS files a build downloads are kept per repository for its next build, within
/// a size, and a store is never removed under a pull using it.
/// </summary>
public sealed class GitLfsCacheTests : IDisposable
{
    private const string Url = "https://github.com/consortio/cronus";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "aldt-lfs-cache-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
    }

    private GitLfsCache NewCache(long maxBytes = 1_000_000) => new(
        new GitLfsCacheOptions { Directory = _root, MaxBytes = maxBytes },
        NullLogger<GitLfsCache>.Instance);

    private static void AddObject(string store, string name, int bytes)
    {
        var dir = Path.Combine(store, "objects", name[..2]);
        Directory.CreateDirectory(dir);
        File.WriteAllBytes(Path.Combine(dir, name), new byte[bytes]);
    }

    [Fact]
    public async Task A_repository_gets_the_same_store_on_every_build_and_others_get_their_own()
    {
        var cache = NewCache();
        string first;
        using (var lease = await cache.EnterAsync(7, Url, TestContext.Current.CancellationToken))
        {
            first = lease!.Value;
            AddObject(first, "abcd", 10);
        }

        using (var again = await cache.EnterAsync(7, Url, TestContext.Current.CancellationToken))
        {
            again!.Value.Should().Be(first);
            File.Exists(Path.Combine(first, "objects", "ab", "abcd")).Should().BeTrue();
        }
        using (var other = await cache.EnterAsync(8, Url, TestContext.Current.CancellationToken))
        {
            other!.Value.Should().NotBe(first);
        }
    }

    [Fact]
    public async Task A_repository_whose_address_changed_starts_on_an_empty_store()
    {
        // Otherwise a pointer in the new repository could reach a file only the old one held.
        var cache = NewCache();
        var ct = TestContext.Current.CancellationToken;
        string before;
        using (var lease = await cache.EnterAsync(7, Url, ct))
        {
            before = lease!.Value;
            AddObject(before, "abcd", 10);
        }

        using var moved = await cache.EnterAsync(7, "https://github.com/consortio/elsewhere", ct);

        moved!.Value.Should().NotBe(before);
        Directory.Exists(Path.Combine(moved.Value, "objects")).Should().BeFalse();
    }

    [Fact]
    public async Task A_cache_size_of_zero_turns_it_off()
    {
        var cache = NewCache(maxBytes: 0);

        (await cache.EnterAsync(7, Url, TestContext.Current.CancellationToken)).Should().BeNull();
        Directory.Exists(_root).Should().BeFalse();
    }

    [Fact]
    public async Task Past_its_size_the_stores_used_longest_ago_go_but_never_one_in_use()
    {
        var cache = NewCache(maxBytes: 250);
        var ct = TestContext.Current.CancellationToken;
        var stores = new Dictionary<int, string>();
        foreach (var id in new[] { 1, 2 })
        {
            using var lease = await cache.EnterAsync(id, Url, ct);
            stores[id] = lease!.Value;
            AddObject(lease.Value, "ab" + id, 100);
        }
        File.SetLastWriteTimeUtc(Path.Combine(stores[1], GitLfsCache.LastUsedFile), DateTime.UtcNow.AddDays(-2));
        File.SetLastWriteTimeUtc(Path.Combine(stores[2], GitLfsCache.LastUsedFile), DateTime.UtcNow.AddDays(-1));

        // Repository 1 is the oldest, but a pull is using it, so repository 2 goes.
        var held = await cache.EnterAsync(1, Url, ct);
        File.SetLastWriteTimeUtc(Path.Combine(stores[1], GitLfsCache.LastUsedFile), DateTime.UtcNow.AddDays(-2));
        using (var third = await cache.EnterAsync(3, Url, ct))
        {
            AddObject(third!.Value, "ab3", 100);
        }

        Directory.Exists(stores[1]).Should().BeTrue();
        Directory.Exists(stores[2]).Should().BeFalse();
        held!.Dispose();
        Directory.Exists(stores[1]).Should().BeTrue("with repository 2 gone the cache fits again");
    }

    [Fact]
    public async Task Two_builds_of_one_repository_pull_one_at_a_time()
    {
        var cache = NewCache();
        var ct = TestContext.Current.CancellationToken;
        var first = await cache.EnterAsync(7, Url, ct);

        var second = cache.EnterAsync(7, Url, ct);
        var other = await cache.EnterAsync(8, Url, ct);
        second.IsCompleted.Should().BeFalse();

        first!.Dispose();
        using var secondLease = await second;
        secondLease.Should().NotBeNull();
        other!.Dispose();
    }

    [Theory]
    [InlineData(null, GitLfsCacheOptions.DefaultGigabytes)]
    [InlineData("", GitLfsCacheOptions.DefaultGigabytes)]
    [InlineData("25", 25)]
    [InlineData("0", 0)]
    [InlineData("-3", 0)]
    public void The_size_setting_is_read_in_gigabytes(string? raw, long expected) =>
        GitLfsCacheOptions.Gigabytes(raw).Should().Be(expected);
}
