using ALDevToolbox.Domain.Entities;
using ALDevToolbox.Domain.ValueObjects;
using ALDevToolbox.Services.Gateways;
using ALDevToolbox.Tests.Auth;
using ALDevToolbox.Tests.Infrastructure;
using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace ALDevToolbox.Tests.Gateways;

/// <summary>
/// The organisation's licence for test runs (v14, <c>.design/test-pipelines.md</c>,
/// "Licence"): only an Admin manages it, it is stored encrypted, a new upload replaces
/// the old one, and its bytes never reach the audit log.
/// </summary>
public sealed class TestLicenceServiceTests : IDisposable
{
    private static readonly DateTimeOffset Start = new(2026, 12, 22, 9, 0, 0, TimeSpan.Zero);
    private static readonly byte[] Licence = "CRONUS partner development licence"u8.ToArray();

    private readonly TestDb _db = new();
    private readonly FakeTimeProvider _clock = new(Start);
    private User _admin = null!;
    private User _editor = null!;

    public TestLicenceServiceTests()
    {
        _admin = GatewayTestKit.SeedUserAsync(_db, TestDb.DefaultOrgId, UserRole.Admin, "admin@cronus.example").GetAwaiter().GetResult();
        _editor = GatewayTestKit.SeedUserAsync(_db, TestDb.DefaultOrgId, UserRole.Editor, "editor@cronus.example").GetAwaiter().GetResult();
        ActAs(_admin);
    }

    public void Dispose() => _db.Dispose();

    [Fact]
    public async Task An_upload_is_stored_encrypted_and_read_back_as_uploaded()
    {
        await Service().UploadAsync("CRONUS.bclicense", Licence);

        await using (var ctx = _db.NewContext())
        {
            var row = await ctx.OrganizationTestLicences.AsNoTracking().SingleAsync();
            row.OrganizationId.Should().Be(TestDb.DefaultOrgId);
            row.ContentEncrypted.Should().NotEqual(Licence, "the file is stored under the key ring, not as uploaded");
            row.Size.Should().Be(Licence.Length);
            row.UploadedByUserId.Should().Be(_admin.Id);
        }

        var summary = await Service().GetAsync();
        summary.Should().NotBeNull();
        summary!.FileName.Should().Be("CRONUS.bclicense");
        summary.UploadedAt.Should().Be(Start.UtcDateTime);
        summary.UploadedBy.Should().Be(_admin.DisplayName);

        var read = await Service().ReadAsync();
        read.Should().NotBeNull();
        read!.Value.FileName.Should().Be("CRONUS.bclicense");
        read.Value.Content.Should().Equal(Licence);
    }

    [Fact]
    public async Task A_second_upload_replaces_the_first()
    {
        await Service().UploadAsync("old.flf", "old"u8.ToArray());
        _clock.Advance(TimeSpan.FromHours(1));
        await Service().UploadAsync(@"C:\licences\CRONUS.bclicense", Licence);

        await using var ctx = _db.NewContext();
        var row = await ctx.OrganizationTestLicences.AsNoTracking().SingleAsync();
        row.FileName.Should().Be("CRONUS.bclicense", "only the file name is kept, never a path");
        (await Service().ReadAsync())!.Value.Content.Should().Equal(Licence);
    }

    [Fact]
    public async Task Two_first_uploads_at_once_leave_one_licence()
    {
        await Task.WhenAll(
            Service().UploadAsync("first.bclicense", Licence),
            Service().UploadAsync("second.bclicense", Licence));

        await using var ctx = _db.NewContext();
        (await ctx.OrganizationTestLicences.AsNoTracking().CountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task An_expiry_date_in_the_file_is_stored_and_a_new_file_replaces_it()
    {
        await Service().UploadAsync("CRONUS.bclicense", "<License><ExpirationDate>2027-03-31</ExpirationDate></License>"u8.ToArray());
        (await Service().GetAsync())!.ExpiresOn.Should().Be(new DateOnly(2027, 3, 31));

        await Service().UploadAsync("CRONUS.flf", Licence);
        (await Service().GetAsync())!.ExpiresOn.Should().BeNull("a date for the old file doesn't carry over to the new one");
    }

    [Fact]
    public async Task An_admin_can_type_the_expiry_date_when_the_file_does_not_show_it()
    {
        await Service().UploadAsync("CRONUS.flf", Licence);

        await Service().SetExpiryAsync(new DateOnly(2027, 6, 30));

        (await Service().GetAsync())!.ExpiresOn.Should().Be(new DateOnly(2027, 6, 30));
    }

    [Theory]
    [InlineData(1999, 12, 31)]
    [InlineData(2040, 1, 1)]
    public async Task An_implausible_expiry_date_is_refused(int year, int month, int day)
    {
        await Service().UploadAsync("CRONUS.flf", Licence);

        var act = () => Service().SetExpiryAsync(new DateOnly(year, month, day));

        (await act.Should().ThrowAsync<PlanValidationException>()).Which.Errors.Should().ContainKey("expiresOn");
    }

    [Theory]
    [InlineData(2027, 3, 31, false, true)]
    [InlineData(2027, 3, 1, false, true)]
    [InlineData(2027, 3, 30, false, true)]
    [InlineData(2027, 4, 1, true, false)]
    public void The_summary_says_when_to_warn(int year, int month, int day, bool expired, bool soon)
    {
        var summary = new TestLicenceSummary("CRONUS.bclicense", 1, Start.UtcDateTime, null, new DateOnly(2027, 3, 31));
        var today = new DateOnly(year, month, day);

        summary.IsExpired(today).Should().Be(expired);
        summary.ExpiresSoon(today).Should().Be(soon);
    }

    [Fact]
    public async Task Remove_deletes_the_licence_and_is_harmless_when_there_is_none()
    {
        await Service().RemoveAsync();
        await Service().UploadAsync("CRONUS.bclicense", Licence);

        await Service().RemoveAsync();

        (await Service().GetAsync()).Should().BeNull();
        (await Service().ReadAsync()).Should().BeNull();
    }

    [Theory]
    [InlineData("", "Choose the licence file")]
    [InlineData("CRONUS.txt", "isn't a Business Central licence")]
    public async Task An_upload_that_is_not_a_licence_file_is_refused_on_the_file_field(string name, string message)
    {
        var act = () => Service().UploadAsync(name, Licence);

        var ex = (await act.Should().ThrowAsync<PlanValidationException>()).Which;
        ex.Errors.Should().ContainKey("file").WhoseValue.Should().Contain(message);
    }

    [Fact]
    public async Task An_empty_or_oversized_file_is_refused()
    {
        var empty = () => Service().UploadAsync("CRONUS.bclicense", []);
        (await empty.Should().ThrowAsync<PlanValidationException>()).Which.Errors["file"].Should().Contain("is empty");

        var big = () => Service().UploadAsync("CRONUS.bclicense", new byte[ALWorkbench.Gateway.Contracts.GatewayLicenceFormats.MaxBytes + 1]);
        (await big.Should().ThrowAsync<PlanValidationException>()).Which.Errors["file"].Should().Contain("larger than");
    }

    [Fact]
    public async Task Only_an_admin_may_see_upload_or_remove_it()
    {
        ActAs(_editor);

        await ((Func<Task>)(() => Service().GetAsync())).Should().ThrowAsync<UnauthorizedAccessException>();
        await ((Func<Task>)(() => Service().UploadAsync("CRONUS.bclicense", Licence))).Should().ThrowAsync<UnauthorizedAccessException>();
        await ((Func<Task>)(() => Service().RemoveAsync())).Should().ThrowAsync<UnauthorizedAccessException>();
    }

    [Fact]
    public async Task Another_organisation_never_sees_it()
    {
        await Service().UploadAsync("CRONUS.bclicense", Licence);
        var other = await GatewayTestKit.SeedUserAsync(_db, TestDb.OtherOrgId, UserRole.Admin, "admin@fabrikam.example");
        _db.OrgContext.CurrentOrganizationId = TestDb.OtherOrgId;
        ActAs(other);

        (await Service().GetAsync()).Should().BeNull();
        (await Service().ReadAsync()).Should().BeNull();
    }

    [Fact]
    public async Task A_licence_that_no_longer_decrypts_reads_as_none()
    {
        await Service().UploadAsync("CRONUS.bclicense", Licence);

        var lostKeys = Service(new EphemeralDataProtectionProvider());

        (await lostKeys.ReadAsync()).Should().BeNull();
    }

    [Fact]
    public async Task The_audit_log_records_the_upload_without_the_file()
    {
        await using (var audited = _db.NewContextWithAudit(TestDb.NewAuditInterceptor()))
        {
            await Service(context: audited).UploadAsync("CRONUS.bclicense", Licence);
        }
        var ciphertexts = new List<string> { await CiphertextAsync() };
        await using (var audited = _db.NewContextWithAudit(TestDb.NewAuditInterceptor()))
        {
            await Service(context: audited).UploadAsync("CRONUS-2027.bclicense", Licence);
        }
        ciphertexts.Add(await CiphertextAsync());
        await using (var audited = _db.NewContextWithAudit(TestDb.NewAuditInterceptor()))
        {
            await Service(context: audited).RemoveAsync();
        }

        await using var ctx = _db.NewContext();
        var entries = await ctx.AuditLog.AsNoTracking()
            .Where(a => a.EntityType == AuditEntityType.TestLicence)
            .ToListAsync();
        entries.Select(e => e.Action).Should().BeEquivalentTo(
            [AuditAction.Created, AuditAction.Updated, AuditAction.Deleted]);
        // A replace and a remove snapshot the row as it was before; neither may carry the file.
        foreach (var entry in entries.Where(e => e.Action != AuditAction.Created))
        {
            var text = entry.SnapshotJson ?? string.Empty;
            text.Should().Contain(".bclicense");
            text.Should().Contain("[redacted]");
            foreach (var ciphertext in ciphertexts) text.Should().NotContain(ciphertext);
        }
    }

    private async Task<string> CiphertextAsync()
    {
        await using var ctx = _db.NewContext();
        return Convert.ToBase64String((await ctx.OrganizationTestLicences.AsNoTracking().SingleAsync()).ContentEncrypted);
    }

    private TestLicenceService Service(IDataProtectionProvider? protection = null, ALDevToolbox.Data.AppDbContext? context = null) =>
        new(context ?? _db.NewContext(), _db.OrgContext, protection ?? _db.DataProtectionProvider, _clock,
            NullLogger<TestLicenceService>.Instance);

    private void ActAs(User user)
    {
        _db.OrgContext.CurrentUserId = user.Id;
        _db.OrgContext.IsSiteAdmin = false;
    }
}
