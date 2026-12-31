using System.Collections.Concurrent;
using System.IO.Compression;
using System.Text.Json;
using ALDevToolbox.Data;
using ALDevToolbox.Domain.Entities;
using ALDevToolbox.Services;
using ALDevToolbox.Services.Backups;
using ALDevToolbox.Services.Configuration;
using ALDevToolbox.Services.Offsite;
using ALDevToolbox.Services.Operations;
using ALDevToolbox.Domain.ValueObjects;
using ALDevToolbox.Tests.Auth;
using ALDevToolbox.Tests.Infrastructure;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace ALDevToolbox.Tests.SiteAdmin;

/// <summary>
/// Which deployment an off-site object belongs to, when two deployments share a
/// bucket and prefix: the per-tenant stamp and its checks (#1257), and the
/// retention prune, which must only ever delete this deployment's objects and
/// must prune per-tenant snapshots too (#1258). Runs against an in-memory
/// storage provider so the prune's choices can be read back exactly.
/// </summary>
public sealed class OffsiteBackupProvenanceTests : IDisposable
{
    private const int RetentionDays = 7;

    private readonly TestDb _db = new();
    private readonly string _root;
    private readonly BackupOptions _options;
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 9, 1, 3, 0, 0, TimeSpan.Zero));
    private readonly InMemoryProvider _store = new();
    private readonly DeploymentIdentity _us;
    private readonly DeploymentIdentity _neighbour;

    public OffsiteBackupProvenanceTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "aldt-offsite-provenance-" + Guid.NewGuid().ToString("N"));
        _options = new BackupOptions { Directory = Path.Combine(_root, "backups") };
        Directory.CreateDirectory(_options.Directory);
        _us = DeploymentIdentity.LoadOrCreate(Path.Combine(_root, "us"), NullLogger.Instance);
        _neighbour = DeploymentIdentity.LoadOrCreate(Path.Combine(_root, "neighbour"), NullLogger.Instance);
        _db.OrgContext.IsSiteAdmin = true;
        _db.OrgContext.CurrentUserId = null;
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
        _db.Dispose();
    }

    private DateTime Now => _clock.GetUtcNow().UtcDateTime;

    // ---- #1258: prune --------------------------------------------------------

    [Fact]
    public async Task Prune_deletes_only_this_deployments_expired_dumps_and_keeps_its_own_newest_three()
    {
        await ConfigureOffsiteAsync();
        PutDump("ours-1", _us, Now.AddDays(-1));
        PutDump("ours-10", _us, Now.AddDays(-10));
        PutDump("ours-11", _us, Now.AddDays(-11));
        PutDump("ours-12", _us, Now.AddDays(-12));
        // The neighbour's three newest are newer than any of ours; they must not
        // take our keep-newest-three places, and its expired dump is not ours to delete.
        PutDump("theirs-0a", _neighbour, Now.AddHours(-1));
        PutDump("theirs-0b", _neighbour, Now.AddHours(-2));
        PutDump("theirs-0c", _neighbour, Now.AddHours(-3));
        PutDump("theirs-30", _neighbour, Now.AddDays(-30));

        await PruneAsync();

        _store.Keys.Should().BeEquivalentTo(
            DumpKey("ours-1"), DumpKey("ours-10"), DumpKey("ours-11"),
            DumpKey("theirs-0a"), DumpKey("theirs-0b"), DumpKey("theirs-0c"), DumpKey("theirs-30"));
    }

    [Fact]
    public async Task Prune_treats_unstamped_dumps_as_ours_when_no_neighbour_shares_the_prefix()
    {
        await ConfigureOffsiteAsync();
        PutDump("legacy-20", null, Now.AddDays(-20));
        PutDump("legacy-21", null, Now.AddDays(-21));
        PutDump("legacy-22", null, Now.AddDays(-22));
        PutDump("legacy-23", null, Now.AddDays(-23));

        await PruneAsync();

        _store.Keys.Should().BeEquivalentTo(DumpKey("legacy-20"), DumpKey("legacy-21"), DumpKey("legacy-22"));
    }

    [Fact]
    public async Task Prune_leaves_unstamped_objects_alone_when_a_neighbour_shares_the_prefix()
    {
        await ConfigureOffsiteAsync();
        PutDump("theirs-1", _neighbour, Now.AddDays(-1));
        PutDump("legacy-20", null, Now.AddDays(-20));
        PutDump("legacy-21", null, Now.AddDays(-21));
        PutDump("legacy-22", null, Now.AddDays(-22));
        PutDump("legacy-23", null, Now.AddDays(-23));
        PutSnapshot(TestDb.DefaultOrgSlug, "legacy-snap", null, Now.AddDays(-40));

        await PruneAsync();

        _store.Keys.Should().HaveCount(6, "nothing unstamped can be told apart from the neighbour's");
    }

    [Fact]
    public async Task Prune_deletes_expired_per_tenant_snapshots_per_organisation_and_keeps_each_ones_newest_three()
    {
        await ConfigureOffsiteAsync();
        PutSnapshot(TestDb.DefaultOrgSlug, "d-1", _us, Now.AddDays(-1));
        PutSnapshot(TestDb.DefaultOrgSlug, "d-20", _us, Now.AddDays(-20));
        PutSnapshot(TestDb.DefaultOrgSlug, "d-21", _us, Now.AddDays(-21));
        PutSnapshot(TestDb.DefaultOrgSlug, "d-22", _us, Now.AddDays(-22));
        PutSnapshot(TestDb.DefaultOrgSlug, "d-legacy-30", null, Now.AddDays(-30));
        PutSnapshot(TestDb.DefaultOrgSlug, "d-theirs-40", _neighbour, Now.AddDays(-40));
        PutSnapshot("other", "o-20", _us, Now.AddDays(-20));
        PutSnapshot("other", "o-21", _us, Now.AddDays(-21));
        // A dump keeps the prefix "ours alone" for the unstamped legacy snapshot.
        PutDump("ours-1", _us, Now.AddDays(-1));

        await PruneAsync();

        _store.Keys.Should().BeEquivalentTo(
            SnapshotKey(TestDb.DefaultOrgSlug, "d-1"), SnapshotKey(TestDb.DefaultOrgSlug, "d-20"), SnapshotKey(TestDb.DefaultOrgSlug, "d-21"),
            SnapshotKey(TestDb.DefaultOrgSlug, "d-theirs-40"),
            SnapshotKey("other", "o-20"), SnapshotKey("other", "o-21"),
            DumpKey("ours-1"));
    }

    [Fact]
    public async Task Prune_does_not_list_the_per_tenant_subtree_for_the_database_backups()
    {
        await ConfigureOffsiteAsync();
        PutDump("ours-1", _us, Now.AddDays(-1));
        PutSnapshot(TestDb.DefaultOrgSlug, "d-1", _us, Now.AddDays(-1));

        await PruneAsync();

        _store.Listings.Should().Contain(("", true));
        _store.Listings.Should().NotContain(("", false), "a recursive listing of the whole prefix pages through every snapshot");
    }

    // ---- #1257: per-tenant stamp --------------------------------------------

    [Fact]
    public async Task Per_tenant_upload_is_stamped_in_its_metadata_and_its_manifest()
    {
        await ConfigureOffsiteAsync();
        var row = await CreateSnapshotAsync(_us);

        var key = await NewOffsite(_us).UploadPerTenantAsync(row.Id, default);

        key.Should().NotBeNull();
        _store.Metadata(key!)[OffsiteBackupService.DeploymentMetadataKey].Should().Be(_us.Id);
        ReadManifest(_store.Body(key!)).deployment_id.Should().Be(_us.Id);
    }

    [Fact]
    public async Task Per_tenant_download_refuses_a_snapshot_stamped_by_another_deployment()
    {
        await ConfigureOffsiteAsync();
        PutSnapshot(TestDb.DefaultOrgSlug, "theirs", _neighbour, Now.AddDays(-1));

        var act = () => NewOffsite(_us).DownloadPerTenantAsync(SnapshotKey(TestDb.DefaultOrgSlug, "theirs"), progress: null, default);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*different deployment*");
        Directory.Exists(Path.Combine(_options.Directory, "tenants", TestDb.DefaultOrgSlug)).Should().BeTrue();
        Directory.GetFiles(Path.Combine(_options.Directory, "tenants", TestDb.DefaultOrgSlug)).Should().BeEmpty();
    }

    [Fact]
    public async Task Per_tenant_download_refuses_an_unstamped_object_whose_manifest_names_another_deployment()
    {
        await ConfigureOffsiteAsync();
        var theirs = await CreateSnapshotAsync(_neighbour);
        var key = SnapshotKey(TestDb.DefaultOrgSlug, "copied");
        _store.Put(key, await File.ReadAllBytesAsync(SnapshotPath(theirs)), metadata: null, Now);

        var act = () => NewOffsite(_us).DownloadPerTenantAsync(key, progress: null, default);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*manifest names a different deployment*");
    }

    [Fact]
    public async Task Per_tenant_download_accepts_this_deployments_own_snapshot()
    {
        await ConfigureOffsiteAsync();
        var row = await CreateSnapshotAsync(_us);
        var key = await NewOffsite(_us).UploadPerTenantAsync(row.Id, default);
        File.Delete(SnapshotPath(row));
        await using (var ctx = _db.NewContext())
        {
            await ctx.PerTenantBackups.Where(b => b.Id == row.Id).ExecuteDeleteAsync();
        }

        var id = await NewOffsite(_us).DownloadPerTenantAsync(key!, progress: null, default);

        id.Should().BeGreaterThan(0);
    }

    [Fact]
    public async Task Restore_refuses_a_snapshot_whose_manifest_names_another_deployment()
    {
        var theirs = await CreateSnapshotAsync(_neighbour);

        await using var ctx = _db.NewContext();
        var act = () => NewPerTenant(ctx, _us).RestoreAsync(theirs.Id);

        (await act.Should().ThrowAsync<PlanValidationException>())
            .Which.Errors.Should().ContainKey("BackupId");
    }

    [Fact]
    public async Task Per_tenant_listing_flags_another_deployments_snapshots()
    {
        await ConfigureOffsiteAsync();
        PutSnapshot(TestDb.DefaultOrgSlug, "ours", _us, Now.AddDays(-1));
        PutSnapshot(TestDb.DefaultOrgSlug, "theirs", _neighbour, Now.AddDays(-2));
        PutSnapshot(TestDb.DefaultOrgSlug, "legacy", null, Now.AddDays(-3));

        var listed = await NewOffsite(_us).ListPerTenantAsync(maxPerOrganization: 50, flagOtherDeployments: true, default);

        listed.ToDictionary(o => o.FileName, o => o.FromAnotherDeployment).Should().BeEquivalentTo(
            new Dictionary<string, bool>
            {
                [$"{TestDb.DefaultOrgSlug}-ours" + PerTenantBackupService.FileSuffix] = false,
                [$"{TestDb.DefaultOrgSlug}-theirs" + PerTenantBackupService.FileSuffix] = true,
                [$"{TestDb.DefaultOrgSlug}-legacy" + PerTenantBackupService.FileSuffix] = false,
            });
    }

    // ---- #1279: whole-database dump provenance and the manifest slug ----------

    [Fact]
    public async Task Dump_download_refuses_a_dump_stamped_by_another_deployment()
    {
        await ConfigureOffsiteAsync();
        PutDump("theirs", _neighbour, Now.AddDays(-1));

        var act = () => NewOffsite(_us).DownloadAsync(DumpKey("theirs"), progress: null, recoverFromAnotherInstallation: false, default);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*different deployment*");
        Directory.GetFiles(_options.Directory).Should().BeEmpty("nothing of another deployment's may land here");
        await using var ctx = _db.NewContext();
        (await ctx.Backups.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Dump_download_accepts_an_unstamped_legacy_dump()
    {
        await ConfigureOffsiteAsync();
        PutDump("legacy", null, Now.AddDays(-1));

        var id = await NewOffsite(_us).DownloadAsync(DumpKey("legacy"), progress: null, recoverFromAnotherInstallation: false, default);

        await using var ctx = _db.NewContext();
        var row = await ctx.Backups.AsNoTracking().SingleAsync(b => b.Id == id);
        row.OffsiteObjectKey.Should().Be(DumpKey("legacy"));
        File.Exists(Path.Combine(_options.Directory, row.FileName)).Should().BeTrue();
    }

    [Fact]
    public async Task Per_tenant_download_refuses_a_snapshot_whose_manifest_names_another_organisation()
    {
        await ConfigureOffsiteAsync();
        var ours = await CreateSnapshotAsync(_us);
        var key = SnapshotKey("other", "moved");
        _store.Put(key, await File.ReadAllBytesAsync(SnapshotPath(ours)), Stamp(_us), Now);

        var act = () => NewOffsite(_us).DownloadPerTenantAsync(key, progress: null, default);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage($"*manifest names org '{TestDb.DefaultOrgSlug}'*");
        Directory.GetFiles(Path.Combine(_options.Directory, "tenants", "other"))
            .Should().BeEmpty("the staging copy is deleted along with the refusal");
        await using var ctx = _db.NewContext();
        (await ctx.PerTenantBackups.CountAsync(b => b.OrganizationId == TestDb.OtherOrgId)).Should().Be(0);
    }

    // ---- #1269: a downloaded dump keeps the date in its name -----------------

    [Theory]
    [InlineData("aldevtoolbox-20260830T020000123Z-scheduled.dump", 123)]
    [InlineData("aldevtoolbox-20260830T020000Z-scheduled.dump", 0)]
    public async Task A_downloaded_dump_is_dated_from_its_name_in_either_stamp_shape(string key, int milliseconds)
    {
        await ConfigureOffsiteAsync();
        _store.Put(key, [1], Stamp(_us), Now.AddDays(-2));

        var id = await NewOffsite(_us).DownloadAsync(key, progress: null, recoverFromAnotherInstallation: false, default);

        await using var ctx = _db.NewContext();
        (await ctx.Backups.AsNoTracking().SingleAsync(b => b.Id == id)).CreatedAt
            .Should().Be(new DateTime(2026, 8, 30, 2, 0, 0, milliseconds, DateTimeKind.Utc), "not the moment it was downloaded");
    }

    // ---- #1322: rebuilding a lost installation on a fresh one ----------------

    [Fact]
    public async Task Recover_only_downloads_the_dump_and_marks_it_trusting_nothing()
    {
        await ConfigureOffsiteAsync();
        await MakeFreshAsync();
        PutDump("lost", _neighbour, Now.AddDays(-1));

        var id = await NewOffsite(_us).DownloadAsync(DumpKey("lost"), progress: null, recoverFromAnotherInstallation: true, default);

        await using var ctx = _db.NewContext();
        (await ctx.Backups.AsNoTracking().SingleAsync(b => b.Id == id)).RecoveredFromDeploymentId.Should().Be(_neighbour.Id);
        _us.Former.Should().BeNull("downloading is not restoring");
        _us.IsForeign(_neighbour.Id).Should().BeTrue();
    }

    [Fact]
    public async Task A_cancelled_recovery_download_trusts_nothing_and_leaves_no_row()
    {
        await ConfigureOffsiteAsync();
        await MakeFreshAsync();
        PutDump("lost", _neighbour, Now.AddDays(-1));
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        var act = () => NewOffsite(_us).DownloadAsync(DumpKey("lost"), progress: null, recoverFromAnotherInstallation: true, cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        _us.Former.Should().BeNull();
        await using var ctx = _db.NewContext();
        (await ctx.Backups.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Restoring_a_recovered_dump_on_a_fresh_installation_takes_over_the_other_installations_backups()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Uses a shell script as a stand-in for pg_restore.");
        await ConfigureOffsiteAsync();
        await MakeFreshAsync();
        var rowId = await AddRecoveredDumpAsync(_neighbour);

        await NewBackups(FakePgRestore()).RestoreAsync(rowId);

        _us.Former!.Id.Should().Be(_neighbour.Id);
        _us.Former.RecordedAtUtc.Should().Be(Now);
        _us.IsForeign(_neighbour.Id).Should().BeFalse("its backups can be restored here now");
        DeploymentIdentity.LoadOrCreate(Path.Combine(_root, "us"), NullLogger.Instance).IsFormer(_neighbour.Id)
            .Should().BeTrue("the takeover is kept beside the id, which the restore does not touch");
    }

    [Fact]
    public async Task Restoring_a_recovered_dump_is_refused_once_this_installation_has_organisations()
    {
        await ConfigureOffsiteAsync();
        var rowId = await AddRecoveredDumpAsync(_neighbour);

        var act = () => NewBackups(FakePgRestore()).RestoreAsync(rowId);

        (await act.Should().ThrowAsync<PlanValidationException>()).Which.Errors["BackupId"].Should().Contain("organisations");
        _us.Former.Should().BeNull();
    }

    [Fact]
    public async Task A_single_organisation_installation_with_a_solution_is_not_fresh()
    {
        await ConfigureOffsiteAsync();
        await MakeFreshAsync();
        await using (var ctx = _db.NewContext())
        {
            var user = NewUser("admin");
            ctx.Users.Add(user);
            await ctx.SaveChangesAsync();
            ctx.OeProjects.Add(new ALDevToolbox.Domain.Entities.ObjectExplorer.OeProject
            {
                OrganizationId = TestDb.SystemOrgId, Name = "CRONUS", CreatedByUserId = user.Id,
                CreatedAt = Now, UpdatedAt = Now,
            });
            await ctx.SaveChangesAsync();
        }
        var rowId = await AddRecoveredDumpAsync(_neighbour);

        await using var checkCtx = _db.NewContext();
        (await NewBackups(FakePgRestore(), checkCtx).RecoveryBlockerAsync()).Should().Contain("solutions");
        var act = () => NewBackups(FakePgRestore()).RestoreAsync(rowId);
        await act.Should().ThrowAsync<PlanValidationException>();
        _us.Former.Should().BeNull();
    }

    [Fact]
    public async Task An_installation_with_users_is_not_fresh_but_its_own_backups_do_not_count()
    {
        await MakeFreshAsync();
        await using (var ctx = _db.NewContext())
        {
            ctx.Users.AddRange(NewUser("admin"), NewUser("colleague"));
            await ctx.SaveChangesAsync();
        }
        await using (var ctx = _db.NewContext())
        {
            (await NewBackups(FakePgRestore(), ctx).RecoveryBlockerAsync()).Should().Contain("users");
            await ctx.Users.Where(u => u.Email.StartsWith("colleague")).ExecuteDeleteAsync();
            (await NewBackups(FakePgRestore(), ctx).RecoveryBlockerAsync()).Should().BeNull();

            ctx.Backups.Add(new Backup { FileName = "own.dump", CreatedAt = Now, Kind = BackupKind.Scheduled });
            await ctx.SaveChangesAsync();
            // The backup a new server takes on its first start must not block
            // recovering the installation it replaces.
            (await NewBackups(FakePgRestore(), ctx).RecoveryBlockerAsync()).Should().BeNull();
        }
    }

    [Fact]
    public async Task A_second_former_installation_is_refused()
    {
        await ConfigureOffsiteAsync();
        await MakeFreshAsync();
        var third = DeploymentIdentity.LoadOrCreate(Path.Combine(_root, "third"), NullLogger.Instance);
        _us.RecordFormer(_neighbour.Id, Now);
        var rowId = await AddRecoveredDumpAsync(third);

        var act = () => NewBackups(FakePgRestore()).RestoreAsync(rowId);

        (await act.Should().ThrowAsync<PlanValidationException>()).Which.Errors["BackupId"].Should().Contain("already taken over");
        _us.Former!.Id.Should().Be(_neighbour.Id);
        var direct = () => _us.RecordFormer(third.Id, Now);
        direct.Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public async Task Retention_never_deletes_the_former_installations_backups()
    {
        await ConfigureOffsiteAsync();
        _us.RecordFormer(_neighbour.Id, Now);
        PutDump("former-1", _neighbour, Now.AddDays(-1));
        PutDump("former-40", _neighbour, Now.AddDays(-40));
        PutSnapshot(TestDb.DefaultOrgSlug, "former-40", _neighbour, Now.AddDays(-40));
        PutDump("ours-1", _us, Now.AddDays(-1));

        await PruneAsync();

        _store.Keys.Should().Contain([DumpKey("former-40"), SnapshotKey(TestDb.DefaultOrgSlug, "former-40")]);
        var listed = await NewOffsite(_us).ListPerTenantAsync(maxPerOrganization: 10, flagOtherDeployments: true, default);
        listed.Should().OnlyContain(o => !o.FromAnotherDeployment, "the former installation's snapshots can be restored here");
    }

    [Fact]
    public async Task Forgetting_the_former_installation_makes_its_backups_foreign_again()
    {
        _us.RecordFormer(_neighbour.Id, Now);
        await using var ctx = _db.NewContext();

        NewBackups(FakePgRestore(), ctx).ForgetFormerInstallation();

        _us.Former.Should().BeNull();
        _us.IsForeign(_neighbour.Id).Should().BeTrue();
        DeploymentIdentity.LoadOrCreate(Path.Combine(_root, "us"), NullLogger.Instance).Former.Should().BeNull();
    }

    [Fact]
    public async Task Dump_download_refuses_a_key_outside_the_configured_prefix()
    {
        await ConfigureOffsiteAsync(prefix: "cronus");
        PutDump("stray", _us, Now);

        var act = () => NewOffsite(_us).DownloadAsync(DumpKey("stray"), progress: null, recoverFromAnotherInstallation: false, default);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*outside the configured prefix*");
    }

    [Fact]
    public async Task The_database_catalogue_flags_another_installations_dumps()
    {
        await ConfigureOffsiteAsync();
        PutDump("ours", _us, Now.AddDays(-1));
        PutDump("theirs", _neighbour, Now.AddDays(-2));

        var listed = await NewOffsite(_us).ListAsync(maxObjects: 10, flagOtherDeployments: true, default);

        listed.ToDictionary(o => o.FileName, o => o.FromAnotherDeployment).Should().BeEquivalentTo(
            new Dictionary<string, bool> { [DumpKey("ours")] = false, [DumpKey("theirs")] = true });
    }

    [Fact]
    public void A_former_id_must_look_like_a_deployment_id()
    {
        var act = () => _us.RecordFormer("../../etc\npasswd", Now);

        act.Should().Throw<ArgumentException>();
        _us.Former.Should().BeNull();
    }

    // ---- #1333: the catalogues cut after sorting, not before -----------------

    [Fact]
    public async Task The_database_catalogue_keeps_the_newest_dumps_when_it_cuts()
    {
        await ConfigureOffsiteAsync();
        // Names sort oldest first, as the timestamped dump names do.
        for (var day = 1; day <= 30; day++)
        {
            PutDump($"2026{day:00}", _us, Now.AddDays(-31 + day));
        }

        var listed = await NewOffsite(_us).ListAsync(maxObjects: 5, flagOtherDeployments: false, default);

        listed.Select(o => o.FileName).Should().Equal(
            DumpKey("202630"), DumpKey("202629"), DumpKey("202628"), DumpKey("202627"), DumpKey("202626"));
    }

    [Fact]
    public async Task The_tenant_catalogue_shows_every_organisations_newest_snapshots_and_reads_only_their_stamps()
    {
        await ConfigureOffsiteAsync();
        foreach (var slug in new[] { "alpha", "bravo", "charlie" })
        {
            for (var day = 1; day <= 20; day++)
            {
                PutSnapshot(slug, $"2026{day:00}", _us, Now.AddDays(-21 + day));
            }
        }

        var listed = await NewOffsite(_us).ListPerTenantAsync(maxPerOrganization: 2, flagOtherDeployments: true, default);

        listed.Select(o => (o.Slug, o.LastModified)).Should().Equal(
            ("alpha", Now.AddDays(-1)), ("alpha", Now.AddDays(-2)),
            ("bravo", Now.AddDays(-1)), ("bravo", Now.AddDays(-2)),
            ("charlie", Now.AddDays(-1)), ("charlie", Now.AddDays(-2)));
        _store.MetadataReads.Should().HaveCount(6, "only the rows shown need their stamp");
    }

    [Fact]
    public async Task Finding_a_dump_checks_its_shape_and_that_it_exists()
    {
        await ConfigureOffsiteAsync();
        PutDump("there", _us, Now);
        PutSnapshot(TestDb.DefaultOrgSlug, "snap", _us, Now);
        var offsite = NewOffsite(_us);

        (await offsite.FindDumpAsync(DumpKey("there"), default)).Should().Be(DumpKey("there"));
        (await offsite.FindDumpAsync(DumpKey("gone"), default)).Should().BeNull("there is no such object");
        (await offsite.FindDumpAsync(SnapshotKey(TestDb.DefaultOrgSlug, "snap"), default)).Should().BeNull("a snapshot is not a dump");
        (await offsite.FindDumpAsync("../" + DumpKey("there"), default)).Should().BeNull();
    }

    [Fact]
    public async Task Finding_a_snapshot_checks_its_shape_and_that_it_exists()
    {
        await ConfigureOffsiteAsync();
        PutDump("there", _us, Now);
        PutSnapshot(TestDb.DefaultOrgSlug, "snap", _us, Now);
        var offsite = NewOffsite(_us);

        (await offsite.FindPerTenantSnapshotAsync(SnapshotKey(TestDb.DefaultOrgSlug, "snap"), default))
            .Should().Be($"{TestDb.DefaultOrgSlug}-snap{PerTenantBackupService.FileSuffix}");
        (await offsite.FindPerTenantSnapshotAsync(SnapshotKey(TestDb.DefaultOrgSlug, "gone"), default)).Should().BeNull();
        (await offsite.FindPerTenantSnapshotAsync(DumpKey("there"), default)).Should().BeNull();
    }

    // ---- #1334: the tenant catalogue knows organisations, not snapshot rows --

    [Fact]
    public async Task Organisation_names_include_organisations_with_no_local_snapshot()
    {
        await using var ctx = _db.NewContext();

        var names = await NewPerTenant(ctx, _us).ListOrganizationNamesAsync(default);

        names.Should().ContainKey("other", "it has no snapshot here, as after a whole-database restore");
        names["other"].Should().Be("Other");
    }

    [Fact]
    public void The_tenant_catalogue_shows_fewer_per_organisation_rather_than_read_more_than_its_cap()
    {
        OffsiteBackupService.PerOrganizationLimit(14, 5).Should().Be(14);
        OffsiteBackupService.PerOrganizationLimit(14, 40).Should().Be(5);
        OffsiteBackupService.PerOrganizationLimit(14, 500).Should().Be(1, "every organisation keeps its newest");
    }

    // ---- plumbing -----------------------------------------------------------

    /// <summary>
    /// The shape of a just-built host: the system org alone, which is the org the
    /// site admin then acts in.
    /// </summary>
    private async Task MakeFreshAsync()
    {
        await using var ctx = _db.NewContext();
        int[] tenants = [TestDb.DefaultOrgId, TestDb.OtherOrgId];
        await ctx.Organizations.Where(o => tenants.Contains(o.Id)).ExecuteDeleteAsync();
        _db.OrgContext.CurrentOrganizationId = TestDb.SystemOrgId;
    }

    private static string DumpKey(string name) => $"aldevtoolbox-{name}{BackupService.BackupFileSuffix}";

    private static string SnapshotKey(string slug, string name) =>
        $"{OffsiteBackupService.PerTenantKeyPrefix}{slug}/{slug}-{name}{PerTenantBackupService.FileSuffix}";

    private void PutDump(string name, DeploymentIdentity? stampedBy, DateTime modified) =>
        _store.Put(DumpKey(name), [1], Stamp(stampedBy), modified);

    private void PutSnapshot(string slug, string name, DeploymentIdentity? stampedBy, DateTime modified) =>
        _store.Put(SnapshotKey(slug, name), [1], Stamp(stampedBy), modified);

    private static Dictionary<string, string>? Stamp(DeploymentIdentity? by) =>
        by is null ? null : new() { [OffsiteBackupService.DeploymentMetadataKey] = by.Id };

    private async Task PruneAsync()
    {
        await using var ctx = _db.NewContext();
        await NewOffsite(_us, ctx).PruneAsync(default);
    }

    private async Task<PerTenantBackup> CreateSnapshotAsync(DeploymentIdentity by)
    {
        await using var ctx = _db.NewContext();
        var row = await NewPerTenant(ctx, by).CreateAsync(TestDb.DefaultOrgId, BackupKind.AdHoc, default);
        _clock.Advance(TimeSpan.FromMinutes(1));
        return row;
    }

    private string SnapshotPath(PerTenantBackup row) => Path.Combine(_options.Directory, "tenants", TestDb.DefaultOrgSlug, row.FileName);

    private static PerTenantBackupManifest ReadManifest(byte[] zipBytes)
    {
        using var zip = new ZipArchive(new MemoryStream(zipBytes), ZipArchiveMode.Read);
        using var stream = zip.GetEntry(PerTenantBackupService.ManifestEntryName)!.Open();
        return JsonSerializer.Deserialize<PerTenantBackupManifest>(stream)!;
    }

    private async Task ConfigureOffsiteAsync(string? prefix = null)
    {
        await using var ctx = _db.NewContext();
        await NewSystemSettings(ctx).SaveOffsiteAsync(new OffsiteSettingsInput(
            Enabled: true, Provider: null, Endpoint: null, Region: "eu-west-1", Bucket: "cronus-backups",
            Prefix: prefix, AccessKey: "access", ClearAccessKey: false, SecretKey: "secret", ClearSecretKey: false,
            ForcePathStyle: false, RetentionDays: RetentionDays));
    }

    /// <summary>A member of the system org, the only org a fresh host has.</summary>
    private User NewUser(string name) => new()
    {
        OrganizationId = TestDb.SystemOrgId, Email = $"{name}@cronus.example", DisplayName = name,
        PasswordHash = "x", Role = UserRole.Admin, Status = UserStatus.Active, CreatedAt = Now,
    };

    /// <summary>A dump downloaded with Recover: the file on disk and its row.</summary>
    private async Task<int> AddRecoveredDumpAsync(DeploymentIdentity madeBy)
    {
        const string fileName = "aldevtoolbox-20260830T020000000Z-scheduled" + BackupService.BackupFileSuffix;
        await File.WriteAllTextAsync(Path.Combine(_options.Directory, fileName), "not a real dump");
        await using var ctx = _db.NewContext();
        var row = new Backup
        {
            FileName = fileName, FileSizeBytes = 15, CreatedAt = Now, Kind = BackupKind.AdHoc, IsPinned = true,
            RecoveredFromDeploymentId = madeBy.Id,
        };
        ctx.Backups.Add(row);
        await ctx.SaveChangesAsync();
        return row.Id;
    }

    /// <summary>
    /// A pg_restore that restores nothing: the restore still drops the schema
    /// and migrates it back, which is all these tests need from it.
    /// </summary>
    private string FakePgRestore()
    {
        var path = Path.Combine(_root, "fake-pg-restore");
        if (!File.Exists(path))
        {
            File.WriteAllText(path, "#!/bin/sh\nexit 0\n");
            // The fake tools are shell scripts; only Unix needs the execute bit.
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        return path;
    }

    private BackupService NewBackups(string pgRestore, AppDbContext? ctx = null) =>
        new(ctx ?? _db.NewContext(), _db.OrgContext, new MaintenanceModeState(), Config(),
            NullLogger<BackupService>.Instance, _clock, _options with { PgRestorePath = pgRestore },
            systemSettings: null, deployment: _us);

    private SystemSettingsService NewSystemSettings(AppDbContext ctx) =>
        new(ctx, _db.DataProtectionProvider, NullLogger<SystemSettingsService>.Instance, _clock);

    private IConfiguration Config() => new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:DefaultConnection"] = _db.ConnectionString,
        })
        .Build();

    private PerTenantBackupService NewPerTenant(AppDbContext ctx, DeploymentIdentity deployment) =>
        new(ctx, _db.OrgContext, _db.NewQuotaGuard(ctx), _db.NewOrganizationConfigService(ctx), Config(),
            NullLogger<PerTenantBackupService>.Instance, _clock, new MaintenanceModeState(), _options, deployment);

    private OffsiteBackupService NewOffsite(DeploymentIdentity deployment, AppDbContext? ctx = null)
    {
        ctx ??= _db.NewContext();
        var backups = new BackupService(
            ctx, _db.OrgContext, new MaintenanceModeState(), Config(),
            NullLogger<BackupService>.Instance, _clock, _options, systemSettings: null, deployment: deployment);
        return new OffsiteBackupService(
            ctx, NewSystemSettings(ctx), backups, NewPerTenant(ctx, deployment),
            new Factory(_store), NullLogger<OffsiteBackupService>.Instance, _clock, deployment);
    }

    private sealed class Factory(InMemoryProvider store) : IOffsiteStorageProviderFactory
    {
        public IOffsiteStorageProvider Create(ResolvedOffsiteSettings settings) => store;
    }

    /// <summary>An object store in a dictionary, recording each listing it is asked for.</summary>
    private sealed class InMemoryProvider : IOffsiteStorageProvider
    {
        private sealed record Entry(byte[] Body, IReadOnlyDictionary<string, string> Metadata, DateTime Modified);

        private readonly ConcurrentDictionary<string, Entry> _objects = new(StringComparer.Ordinal);

        public ConcurrentBag<(string Prefix, bool TopLevelOnly)> Listings { get; } = new();

        public IReadOnlyCollection<string> Keys => _objects.Keys.ToList();

        public IReadOnlyDictionary<string, string> Metadata(string key) => _objects[key].Metadata;

        public byte[] Body(string key) => _objects[key].Body;

        public void Put(string key, byte[] body, IReadOnlyDictionary<string, string>? metadata, DateTime modified) =>
            _objects[key] = new Entry(body, metadata ?? new Dictionary<string, string>(), modified);

        public Task<OffsiteTestResult> TestConnectionAsync(CancellationToken ct) =>
            Task.FromResult(new OffsiteTestResult(true, "ok"));

        public async Task UploadAsync(string key, Stream content, string contentType,
            IReadOnlyDictionary<string, string> metadata, CancellationToken ct)
        {
            using var buffer = new MemoryStream();
            await content.CopyToAsync(buffer, ct);
            Put(key, buffer.ToArray(), new Dictionary<string, string>(metadata), DateTime.UtcNow);
        }

        public Task<OffsiteDownload> OpenReadAsync(string key, CancellationToken ct)
        {
            var entry = _objects[key];
            return Task.FromResult(new OffsiteDownload(new MemoryStream(entry.Body), entry.Metadata, entry.Body.Length));
        }

        public ConcurrentBag<string> MetadataReads { get; } = new();

        public Task<IReadOnlyDictionary<string, string>> GetMetadataAsync(string key, CancellationToken ct)
        {
            MetadataReads.Add(key);
            // Both SDKs throw for a missing object; KeyNotFoundException stands in.
            return Task.FromResult(_objects[key].Metadata);
        }

        public Task<bool> ExistsAsync(string key, CancellationToken ct) => Task.FromResult(_objects.ContainsKey(key));

        public Task<IReadOnlyList<OffsiteStorageObject>> ListAsync(string prefix, bool topLevelOnly, CancellationToken ct)
        {
            Listings.Add((prefix, topLevelOnly));
            // Key order, as S3 and Azure both list.
            IReadOnlyList<OffsiteStorageObject> listed = _objects
                .Where(o => o.Key.StartsWith(prefix, StringComparison.Ordinal))
                .Where(o => !topLevelOnly || !o.Key[prefix.Length..].Contains('/'))
                .OrderBy(o => o.Key, StringComparer.Ordinal)
                .Select(o => new OffsiteStorageObject(o.Key, o.Value.Body.Length, o.Value.Modified))
                .ToList();
            return Task.FromResult(listed);
        }

        public Task DeleteAsync(IReadOnlyCollection<string> keys, CancellationToken ct)
        {
            foreach (var key in keys) _objects.TryRemove(key, out _);
            return Task.CompletedTask;
        }
    }
}
