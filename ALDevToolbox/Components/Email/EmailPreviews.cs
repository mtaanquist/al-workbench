using ALDevToolbox.Services.ObjectExplorer.Bc;
using ALDevToolbox.Services;
using ALDevToolbox.Services.Email;
using ALDevToolbox.Services.Notifications;

namespace ALDevToolbox.Components.Email;

/// <summary>
/// One email as the preview page shows it: a name and a line on when it is
/// sent, both in the words of the site administrator reading the page, and
/// how to render it with sample data.
/// </summary>
/// <param name="Key">Stable slug for the page's query string.</param>
/// <param name="Component">The email component, so a test can check every email has a preview.</param>
public sealed record EmailPreview(
    string Key,
    string Name,
    string WhenSent,
    Type Component,
    Func<EmailRenderer, CancellationToken, Task<EmailContent>> RenderAsync);

/// <summary>
/// Every email the app sends, with sample data, for the preview tab on
/// /site-admin/email (issue #1030). A new email registers here and gets a
/// preview with no page change; <c>EmailPreviewTests</c> fails while an email
/// component has no entry.
///
/// <para>
/// Sample data is CRONUS throughout, and every link points at
/// <see cref="SampleOrigin"/>, a reserved <c>.example</c> name, so a click in
/// a preview (or in a preview sent to yourself) goes nowhere. Never a real
/// token: a working reset link has no business on an admin page.
/// </para>
/// </summary>
public static class EmailPreviews
{
    public const string SampleOrigin = "https://workbench.cronus.example";

    private const string Person = "Alex Hansen";
    private const string Admin = "Sam Berg";
    private const string Organization = "CRONUS A/S";
    private const string SampleToken = "token=preview";
    private static readonly string[] SampleApps = ["CRONUS Coffee 1.4.0.0", "CRONUS Coffee Reports 1.4.0.0"];

    public static IReadOnlyList<EmailPreview> All { get; } =
    [
        new("password-reset", "Password reset link",
            "When someone asks to reset their password on the sign-in page.",
            typeof(PasswordResetEmail),
            (r, ct) => PasswordResetEmail.RenderAsync(r, Person, $"{SampleOrigin}/reset-password?{SampleToken}", ct)),
        new("sign-in-link", "Sign-in link",
            "When someone asks for a sign-in link instead of typing their password.",
            typeof(MagicLinkEmail),
            (r, ct) => MagicLinkEmail.RenderAsync(r, Person, $"{SampleOrigin}/auth/magic?{SampleToken}", ct)),
        new("passkey-added", "Passkey added",
            "To the account's own address whenever someone adds a passkey to it, so a passkey the owner did not add does not go unnoticed.",
            typeof(PasskeyAddedEmail),
            (r, ct) => PasskeyAddedEmail.RenderAsync(r, Person, "Work laptop", "14 Oct 2026, 09:12 UTC",
                $"{SampleOrigin}/account/security", ct)),
        new("authenticator-app-on", "Authenticator app set up",
            "To the account's own address whenever an authenticator app is set up for it, so a second step the owner did not add does not go unnoticed.",
            typeof(AuthenticatorAppChangedEmail),
            (r, ct) => AuthenticatorAppChangedEmail.RenderAsync(r, Person, true, "14 Oct 2026, 09:12 UTC",
                $"{SampleOrigin}/account/security", ct)),
        new("authenticator-app-off", "Authenticator app turned off",
            "To the account's own address whenever its authenticator app is turned off.",
            typeof(AuthenticatorAppChangedEmail),
            (r, ct) => AuthenticatorAppChangedEmail.RenderAsync(r, Person, false, "14 Oct 2026, 09:12 UTC",
                $"{SampleOrigin}/account/security", ct)),
        new("access-token-created", "Access token created",
            "To the account's own address whenever someone creates an access token for it, so a token the owner did not make does not go unnoticed.",
            typeof(AccessTokenCreatedEmail),
            (r, ct) => AccessTokenCreatedEmail.RenderAsync(r, Person, "Cursor on laptop", "14 Oct 2026, 09:12 UTC", "12 Jan 2027",
                $"{SampleOrigin}/account/ai", ct)),
        new("two-factor-code", "Two-factor code",
            "When someone signs in with an emailed code as their second step, or turns that step on.",
            typeof(MfaCodeEmail),
            (r, ct) => MfaCodeEmail.RenderAsync(r, Person, "482913", ct)),
        new("signup-verification", "Email address verification",
            "The first step of signing up: confirms the address belongs to the person signing up.",
            typeof(SignupVerificationEmail),
            (r, ct) => SignupVerificationEmail.RenderAsync(r, $"{SampleOrigin}/signup/verify?{SampleToken}", "123456", ct)),
        new("signup-pending", "New signup - notice to admins",
            "To an organisation's administrators when someone asks to join it.",
            typeof(SignupPendingEmail),
            (r, ct) => SignupPendingEmail.RenderAsync(r, Admin, "alex.hansen@cronus.example", Organization,
                $"{SampleOrigin}/admin/administration/users", ct)),
        new("signup-approved", "Signup approved",
            "When an administrator approves someone who asked to join. Listed as a signup decision under Delivery.",
            typeof(SignupApprovedEmail),
            (r, ct) => SignupApprovedEmail.RenderAsync(r, Person, Organization, $"{SampleOrigin}/login", ct)),
        new("signup-declined", "Signup declined",
            "When an administrator declines someone who asked to join. Listed as a signup decision under Delivery.",
            typeof(SignupDeclinedEmail),
            (r, ct) => SignupDeclinedEmail.RenderAsync(r, Person, Organization, ct)),
        new("invite", "Invitation to join",
            "When an administrator invites someone by email. The welcome note is optional.",
            typeof(InviteEmail),
            (r, ct) => InviteEmail.RenderAsync(r, Admin, Organization, "Editor",
                "Welcome aboard. Start with the solutions page.", $"{SampleOrigin}/accept-invite?{SampleToken}", ct)),
        new("email-change", "New email address confirmation",
            "To the new address when an administrator changes someone's email.",
            typeof(EmailChangeConfirmEmail),
            (r, ct) => EmailChangeConfirmEmail.RenderAsync(r, Person, $"{SampleOrigin}/account/email-change/confirm?{SampleToken}",
                "15 Oct 2026, 09:00 (Europe/Copenhagen)", "17 Oct 2026, 09:00 (Europe/Copenhagen)", ct)),
        new("email-change-requested", "Email change notice - change requested",
            "To the current address when an administrator asks to change someone's email, with a link to stop the change.",
            typeof(EmailChangeRequestedEmail),
            (r, ct) => EmailChangeRequestedEmail.RenderAsync(r, Person, Admin, "sam.berg@cronus.example", "alex.hansen@cronus.example",
                "15 Oct 2026, 09:00 (Europe/Copenhagen)", $"{SampleOrigin}/account/email-change/cancel?{SampleToken}", ct)),
        new("email-changed", "Email change notice - change made",
            "To the old address once the new address confirms an administrator's email change.",
            typeof(EmailChangedEmail),
            (r, ct) => EmailChangedEmail.RenderAsync(r, Person, "alex.hansen@cronus.example", ct)),
        new("build-failed", "Nightly check failed",
            "When a build someone started, or the nightly check against an upcoming Business Central version, fails after working. Sent again only once it works.",
            typeof(BuildNotificationEmail),
            (r, ct) => BuildNotificationEmail.RenderAsync(r, Person, Organization, "CRONUS Coffee", "Main",
                failed: true, nightlyCheck: true, target: "Next minor", bcVersion: "27.1",
                failureMessage: "CRONUS Coffee Reports: CoffeeSales.Report.al(41,17): error AL0118: The name 'Brew' does not exist in the current context.",
                $"{SampleOrigin}/pipelines/12?build=345", $"{SampleOrigin}{NotificationService.SettingsPath}", ct)),
        new("build-working-again", "Build working again",
            "When builds that were failing work again.",
            typeof(BuildNotificationEmail),
            (r, ct) => BuildNotificationEmail.RenderAsync(r, Person, Organization, "CRONUS Coffee", "Main",
                failed: false, nightlyCheck: false, target: null, bcVersion: "26.4",
                failureMessage: null, $"{SampleOrigin}/pipelines/12?build=351", $"{SampleOrigin}{NotificationService.SettingsPath}", ct)),
        new("deployment-waiting", "Deployment waiting for approval",
            "When a new build is ready to deploy through a deployment pipeline that waits for approval. Sent straight away even to people who chose a digest.",
            typeof(DeploymentNotificationEmail),
            (r, ct) => DeploymentNotificationEmail.RenderAsync(r, Person, Organization, DeploymentOutcome.WaitingForApproval,
                "CRONUS Coffee", "Coffee to Production", "Production", SampleApps, null,
                $"{SampleOrigin}/pipelines/deployments/7", $"{SampleOrigin}{NotificationService.SettingsPath}", ct)),
        new("deployment-failed", "Deployment failed",
            "To whoever started or approved a deployment, when it fails. A finished deployment sends a similar email.",
            typeof(DeploymentNotificationEmail),
            (r, ct) => DeploymentNotificationEmail.RenderAsync(r, Person, Organization, DeploymentOutcome.Failed,
                "CRONUS Coffee", "Coffee to Production", "Production", SampleApps,
                "CRONUS Coffee 1.4.0.0 failed: the extension could not be installed because a newer version is already there.",
                $"{SampleOrigin}/pipelines/deployments/7", $"{SampleOrigin}{NotificationService.SettingsPath}", ct)),
        new("upgrade-action-failed", "Scheduled change failed",
            "To whoever scheduled a change on an environment, such as an app install or a new update date, when it fails. One that runs, or that could not be confirmed, sends a similar email.",
            typeof(UpgradeActionEmail),
            (r, ct) => UpgradeActionEmail.RenderAsync(r, Person, Organization, UpgradeActionResult.Failed, "Install CRONUS Coffee.app",
                "CRONUS Coffee", "Production",
                "CRONUS Coffee.app wasn't installed. Reason given at the time: The extension depends on CRONUS Base 2.1.0.0, which isn't installed.",
                $"{SampleOrigin}/environments/4/history", $"{SampleOrigin}{NotificationService.SettingsPath}", ct)),
        new("ready-to-check", "Environment ready to check",
            "To the person assigned to check an environment on a planned upgrade, or whoever planned it when nobody is, once the environment is on the target version.",
            typeof(EnvironmentReadyToCheckEmail),
            (r, ct) => EnvironmentReadyToCheckEmail.RenderAsync(r, Person, Organization, "CRONUS Coffee", "Production", "27.1.38615.0",
                "Spring release 2026", assigned: true, $"{SampleOrigin}/upgrades/3", $"{SampleOrigin}{NotificationService.SettingsPath}", ct)),
        new("update-moved", "Business Central update moved",
            "To the people who follow a solution, when Business Central moves the date of an environment's next update. A newly scheduled update, and one a week from its latest possible date, send similar emails.",
            typeof(EnvironmentUpdateEmail),
            (r, ct) => EnvironmentUpdateEmail.RenderAsync(r, Person, Organization, BcUpdateScheduleChangeKind.Moved,
                "CRONUS Coffee", "Production", "27.1", "Sat 24 Oct 2026", "Sat 7 Nov 2026", "Sat 17 Oct 2026",
                $"{SampleOrigin}/environments/4", $"{SampleOrigin}{NotificationService.SettingsPath}", ct)),
        new("gateway-offline", "Gateway offline",
            "To an organisation's administrators when one of its on-premises gateways stops checking in. One that comes back sends a similar email.",
            typeof(GatewayStatusEmail),
            (r, ct) => GatewayStatusEmail.RenderAsync(r, Admin, Organization, "CRONUS server room", "CRONUS-BC01", offline: true,
                "14 Oct 2026, 09:12 UTC", $"{SampleOrigin}/admin/administration/gateways", $"{SampleOrigin}{NotificationService.SettingsPath}", ct)),
        new("automation-paused", "Automation paused",
            "To an organisation's administrators, once, when the person who turned automatic pull requests or builds on can no longer reach the repositories on GitHub or is disabled. It lists the solutions affected.",
            typeof(AutomationPausedEmail),
            (r, ct) => AutomationPausedEmail.RenderAsync(r, Admin, Organization, "Anna Berg", deactivated: false,
                ["CRONUS Coffee", "CRONUS Furniture", "CRONUS Logistics"],
                $"{SampleOrigin}/repositories?show=paused", $"{SampleOrigin}{NotificationService.SettingsPath}", ct)),
        new("licence-expiry", "Licence expires soon",
            "To a solution's followers 30 and 7 days before an on-premises environment's Business Central licence expires, and once more when it has.",
            typeof(LicenceExpiryEmail),
            (r, ct) => LicenceExpiryEmail.RenderAsync(r, Person, Organization, "CRONUS Coffee", "Production", "Sat 14 Nov 2026", 30,
                $"{SampleOrigin}/environments/4", $"{SampleOrigin}{NotificationService.SettingsPath}", ct)),
        new("sealed-link-opened", "Sealed link opened",
            "To whoever created a Sealed link, each time it is opened. One that locks after too many wrong passphrases sends a similar email.",
            typeof(SealedLinkEmail),
            (r, ct) => SealedLinkEmail.RenderAsync(r, Person, Organization, "Entra secret for CRONUS", lockedOut: false,
                "at 12:40 UTC on 26 Oct 2026 from 203.0.113.4", viewsLeft: 0, maxAttempts: 5,
                $"{SampleOrigin}/sealed", $"{SampleOrigin}{NotificationService.SettingsPath}", ct)),
        new("digest", "Daily digest",
            "At 06:00 UTC to people who chose a daily digest for some notifications; the weekly one goes out on Mondays.",
            typeof(DigestEmail),
            (r, ct) => DigestEmail.RenderAsync(r, Person, Organization, weekly: false,
            [
                new DigestSection("Builds",
                [
                    new NotificationDigestEntry("Nightly check failed: CRONUS Coffee - Main (Next minor)",
                        "CRONUS Coffee Reports: error AL0118: The name 'Brew' does not exist in the current context.",
                        $"{SampleOrigin}/pipelines/12?build=345", "CRONUS Coffee"),
                ]),
                new DigestSection("Deployments",
                [
                    new NotificationDigestEntry("Deployed: CRONUS Coffee to Production", null,
                        $"{SampleOrigin}/pipelines/deployments/7", "CRONUS Coffee"),
                    new NotificationDigestEntry("Deployment failed: CRONUS Coffee to Sandbox",
                        "CRONUS Coffee 1.4.0.0 failed: a newer version is already installed.",
                        $"{SampleOrigin}/pipelines/deployments/8", "CRONUS Coffee"),
                ]),
            ], $"{SampleOrigin}{NotificationService.SettingsPath}", ct)),
        new("test", "Test email",
            "When a site administrator sends a test from the email settings.",
            typeof(SiteAdminTestEmail),
            (r, ct) => SiteAdminTestEmail.RenderAsync(r, Person, ct)),
    ];

    public static EmailPreview? Find(string? key) =>
        All.FirstOrDefault(p => string.Equals(p.Key, key, StringComparison.Ordinal));
}
