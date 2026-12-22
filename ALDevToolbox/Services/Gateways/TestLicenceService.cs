using System.Security.Cryptography;
using ALDevToolbox.Data;
using ALDevToolbox.Domain.Entities;
using ALDevToolbox.Domain.ValueObjects;
using ALWorkbench.Gateway.Contracts;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace ALDevToolbox.Services.Gateways;

/// <summary>What the Business Central page shows about the organisation's licence for test runs.</summary>
public sealed record TestLicenceSummary(string FileName, int Size, DateTime UploadedAt, string? UploadedBy, DateOnly? ExpiresOn = null)
{
    /// <summary>How many days before the expiry date the page starts warning.</summary>
    public const int WarnDays = 30;

    /// <summary>Whether the licence has run out on <paramref name="today"/>: valid through its expiry date, gone the day after.</summary>
    public bool IsExpired(DateOnly today) => ExpiresOn is { } d && today > d;

    /// <summary>Whether the licence runs out within <see cref="WarnDays"/> of <paramref name="today"/> and hasn't yet.</summary>
    public bool ExpiresSoon(DateOnly today) => ExpiresOn is { } d && !IsExpired(today) && d.DayNumber - today.DayNumber <= WarnDays;
}

/// <summary>
/// The Business Central licence an organisation's test runs import into their test
/// containers (v14, <c>.design/test-pipelines.md</c>, "Licence"): upload, replace,
/// remove, and read back for a test run. Admin only, checked here as well as on the page.
///
/// <para>The file is encrypted with the Data Protection key ring under
/// <see cref="ProtectionPurpose"/> and never offered for download: a partner licence
/// works for every customer. Losing the key ring means uploading it again, which
/// <see cref="ReadAsync"/> reports as no licence rather than an error.</para>
/// </summary>
public sealed class TestLicenceService
{
    /// <summary>
    /// The Data Protection purpose. Like every purpose string it is a decryption key in
    /// all but name: never change it, or every stored licence stops decrypting.
    /// </summary>
    public const string ProtectionPurpose = "ALDevToolbox.OrganizationTestLicence";

    private readonly AppDbContext _db;
    private readonly IOrganizationContext _orgContext;
    private readonly IDataProtector _protector;
    private readonly TimeProvider _clock;
    private readonly ILogger<TestLicenceService> _logger;

    public TestLicenceService(
        AppDbContext db,
        IOrganizationContext orgContext,
        IDataProtectionProvider protection,
        TimeProvider clock,
        ILogger<TestLicenceService> logger)
    {
        _db = db;
        _orgContext = orgContext;
        _protector = protection.CreateProtector(ProtectionPurpose);
        _clock = clock;
        _logger = logger;
    }

    private int RequireOrganizationId() => _orgContext.CurrentOrganizationId
        ?? throw new InvalidOperationException("No organisation in scope; test licence used outside an authenticated request.");

    /// <summary>The licence on file, or null when none has been uploaded.</summary>
    public async Task<TestLicenceSummary?> GetAsync(CancellationToken ct = default)
    {
        await GatewayService.EnsureAdminAsync(_db, _orgContext, ct);
        return await _db.OrganizationTestLicences.AsNoTracking()
            .Select(l => new TestLicenceSummary(
                l.FileName, l.Size, l.UploadedAt, l.UploadedBy == null ? null : l.UploadedBy.DisplayName, l.ExpiresOn))
            .FirstOrDefaultAsync(ct);
    }

    /// <summary>Stores <paramref name="content"/> as the organisation's licence for test runs, replacing any before it.</summary>
    /// <exception cref="PlanValidationException">On <c>file</c>: no file, an empty or oversized one, or not a licence file.</exception>
    public async Task UploadAsync(string? fileName, byte[] content, CancellationToken ct = default)
    {
        await GatewayService.EnsureAdminAsync(_db, _orgContext, ct);
        var orgId = RequireOrganizationId();

        // Only the name is kept: a browser sends just that, but a Windows path from
        // any other caller must not land in the row (Path.GetFileName on Linux keeps it).
        var name = (fileName ?? string.Empty).Trim();
        name = name[(name.LastIndexOfAny(['/', '\\']) + 1)..];
        string? problem =
            name.Length == 0 || name.Length > 255 ? "Choose the licence file to upload."
            : content.Length == 0 ? $"{name} is empty. Choose the licence file again."
            : content.Length > GatewayLicenceFormats.MaxBytes
                ? $"{name} is larger than {GatewayLicenceFormats.MaxBytes / (1024 * 1024)} MB. A Business Central licence is a few kilobytes: check that this is the licence file."
            : GatewayLicenceFormats.FormatOf(name) is null
                ? $"{name} isn't a Business Central licence. Choose a .bclicense file (or a .flf for an older version)."
            : null;
        if (problem is not null)
        {
            throw new PlanValidationException(new Dictionary<string, string> { ["file"] = problem });
        }

        var encrypted = _protector.Protect(content);
        var sha = Convert.ToHexStringLower(SHA256.HashData(content));
        // A new file brings its own date, or none: a date typed for the old file doesn't carry over.
        var expiresOn = TestLicenceExpiry.TryRead(content);
        // One row per organisation. Two Admins uploading the first licence at once would
        // both find none, and the second insert hits the unique index: that one then
        // replaces the row the first wrote, as if it had come a moment later.
        for (var attempt = 0; ; attempt++)
        {
            var row = await _db.OrganizationTestLicences.FirstOrDefaultAsync(ct);
            var adding = row is null;
            row ??= new OrganizationTestLicence { OrganizationId = orgId };
            row.FileName = name;
            row.ContentEncrypted = encrypted;
            row.Size = content.Length;
            row.Sha256 = sha;
            row.UploadedByUserId = _orgContext.CurrentUserId;
            row.UploadedAt = _clock.GetUtcNow().UtcDateTime;
            row.ExpiresOn = expiresOn;
            if (adding) _db.OrganizationTestLicences.Add(row);
            try
            {
                await _db.SaveChangesAsync(ct);
                break;
            }
            catch (DbUpdateException ex) when (adding && attempt == 0 && DbErrors.IsUniqueViolation(ex))
            {
                // The page keeps its DbContext: the refused insert must not ride along on the retry.
                _db.Entry(row).State = EntityState.Detached;
            }
        }

        _logger.LogInformation(
            "Licence for test runs {FileName} ({Size} bytes) uploaded for organisation {OrganizationId}.",
            name, content.Length, orgId);
    }

    /// <summary>
    /// Sets the expiry date by hand, for a licence file that doesn't show it as text.
    /// Null clears it. Does nothing when no licence is on file.
    /// </summary>
    /// <exception cref="PlanValidationException">On <c>expiresOn</c>: a date before 2000 or more than ten years ahead.</exception>
    public async Task SetExpiryAsync(DateOnly? expiresOn, CancellationToken ct = default)
    {
        await GatewayService.EnsureAdminAsync(_db, _orgContext, ct);
        var today = DateOnly.FromDateTime(_clock.GetUtcNow().UtcDateTime);
        if (expiresOn is { } d && (d.Year < 2000 || d > today.AddYears(10)))
        {
            throw new PlanValidationException(new Dictionary<string, string>
            {
                ["expiresOn"] = "Enter a date between 2000 and ten years from now.",
            });
        }
        var row = await _db.OrganizationTestLicences.FirstOrDefaultAsync(ct);
        if (row is null) return;
        row.ExpiresOn = expiresOn;
        await _db.SaveChangesAsync(ct);
    }

    /// <summary>Removes the licence; test runs then use the container's own demo licence.</summary>
    public async Task RemoveAsync(CancellationToken ct = default)
    {
        await GatewayService.EnsureAdminAsync(_db, _orgContext, ct);
        var row = await _db.OrganizationTestLicences.FirstOrDefaultAsync(ct);
        if (row is null) return;
        _db.OrganizationTestLicences.Remove(row);
        await _db.SaveChangesAsync(ct);
        _logger.LogInformation("Licence for test runs removed for organisation {OrganizationId}.", row.OrganizationId);
    }

    /// <summary>
    /// The licence file as uploaded, for a test run to send to its test host. Null when
    /// there is none, or when it no longer decrypts because the key ring was lost: an
    /// Admin then has to upload it again, which the run says. No admin check: a test
    /// run reads it for whoever started the run.
    /// </summary>
    public async Task<(string FileName, byte[] Content)?> ReadAsync(CancellationToken ct = default)
    {
        var row = await _db.OrganizationTestLicences.AsNoTracking()
            .Select(l => new { l.FileName, l.ContentEncrypted })
            .FirstOrDefaultAsync(ct);
        if (row is null) return null;
        try
        {
            return (row.FileName, _protector.Unprotect(row.ContentEncrypted));
        }
        catch (CryptographicException ex)
        {
            _logger.LogWarning(ex, "The licence for test runs no longer decrypts; the Data Protection key ring has changed. Upload it again.");
            return null;
        }
    }
}
