namespace ALDevToolbox.Domain.Entities;

/// <summary>
/// The Business Central licence an organisation's test runs import into their test
/// containers (v14, <c>.design/test-pipelines.md</c>, "Licence"). At most one per
/// organisation; uploading again replaces it.
///
/// <para>Typically a partner development licence, which works for every customer, so
/// the file is kept encrypted with the Data Protection key ring and never offered for
/// download. The customer licences uploaded to on-premises environments
/// (<see cref="ObjectExplorer.OeProjectLicense"/>) are the customer's own and stay
/// plain.</para>
/// </summary>
public class OrganizationTestLicence
{
    public int Id { get; set; }

    public int OrganizationId { get; set; }
    public Organization? Organization { get; set; }

    /// <summary>The file's name as uploaded, so an Admin can tell which licence this is.</summary>
    public string FileName { get; set; } = string.Empty;

    /// <summary>The file, protected under <c>TestLicenceService.ProtectionPurpose</c>.</summary>
    public byte[] ContentEncrypted { get; set; } = Array.Empty<byte>();

    /// <summary>Size of the file before encryption, in bytes.</summary>
    public int Size { get; set; }

    /// <summary>
    /// Lower-case hex SHA-256 of the file before encryption: what a test host checks the
    /// file it receives against, and how the audit log tells two uploads apart.
    /// </summary>
    public string Sha256 { get; set; } = string.Empty;

    public int? UploadedByUserId { get; set; }
    public User? UploadedBy { get; set; }

    public DateTime UploadedAt { get; set; }

    /// <summary>
    /// The last day the licence is valid, read from the file when it shows it, else typed
    /// by the Admin; null when neither. The page warns as it nears. See
    /// <c>TestLicenceExpiry</c>.
    /// </summary>
    public DateOnly? ExpiresOn { get; set; }
}
