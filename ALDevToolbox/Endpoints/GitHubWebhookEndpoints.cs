using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ALDevToolbox.Services;
using ALDevToolbox.Services.GitHub;
using ALDevToolbox.Services.ObjectExplorer.Projects;
using ALDevToolbox.Services.Operations;

namespace ALDevToolbox.Endpoints;

/// <summary>
/// The workbench's one inbound route: GitHub telling us a pull request opened,
/// reopened or gained a new commit, so the compile gate (#627) can answer "does
/// this still build?" on the pull request itself.
///
/// <para>Phase 1 had no such route on purpose - "nothing needs GitHub to call us".
/// This one exists because a check run is by definition something GitHub asks for,
/// and it is written to be the smallest inbound surface that can be: anonymous,
/// antiforgery-disabled (there is no browser and no cookie), open only to the
/// addresses GitHub publishes for its webhooks (#1201), rate-limited per
/// source address, capped at a megabyte (25 MB for a push), and doing nothing at all until an
/// HMAC-SHA256 over the raw body matches the deployment's stored webhook secret.
/// A delivery that verifies is parsed and enqueued; nothing here reads or writes
/// the database, and nothing here decides which organisation a delivery belongs
/// to. See <c>.design/github-integration-phase2.md</c> (#627).</para>
///
/// <para>The same route also takes <c>push</c> deliveries and merged pull
/// requests (#963), so a build pipeline can tell when the branch it watches has
/// moved past what it last built. The worker records those, and a push also starts
/// a build on each pipeline that builds on push, unless it was forced or deleted
/// the branch (#1079); they pass the same secret,
/// size and signature checks first.</para>
/// </summary>
public static class GitHubWebhookEndpoints
{
    /// <summary>Where GitHub posts. Copied into the App's Webhook URL box by the SiteAdmin.</summary>
    public const string WebhookPath = "/github/webhook";

    /// <summary>Rate-limit policy name for the webhook, registered in <c>OperationsRegistration</c>.</summary>
    public const string WebhookRateLimitPolicy = "github-webhook";

    /// <summary>
    /// A megabyte: the cap for every event except <c>push</c>. A
    /// <c>pull_request</c> event is a few kilobytes of metadata and we read the
    /// whole body into memory to hash it, so the cap is set to what the event
    /// actually is, not to what the largest event could be.
    /// </summary>
    public const int MaxRequestBodyBytes = 1_000_000;

    /// <summary>
    /// GitHub's own documented ceiling for a delivery, 25&#160;MB, and the cap for a
    /// <c>push</c> (#1126). A push lists up to twenty commits with every file each
    /// one added, removed or changed, so a large import or a merge touching
    /// thousands of files goes well past a megabyte, and a refused push is a build
    /// that never happens. This is also the route's socket-level limit; the
    /// smaller cap for every other event is applied while the body is read.
    /// </summary>
    public const int MaxPushBodyBytes = 25 * 1024 * 1024;

    /// <summary>
    /// Where a body read starts before it grows. The buffer follows the bytes that
    /// have actually arrived, never the declared length, so a delivery that claims
    /// 25 MB and then trickles costs only what it has sent (#1174).
    /// </summary>
    private const int InitialBodyBufferBytes = 64 * 1024;

    /// <summary>The pull-request actions worth a build. Everything else is a no-op we answer 204 to.</summary>
    private static readonly HashSet<string> BuildableActions =
        new(StringComparer.OrdinalIgnoreCase) { "opened", "synchronize", "reopened" };

    /// <summary>
    /// The two values of GitHub's <c>author_association</c> that mean the author
    /// is inside the organisation the repository belongs to. Everything else -
    /// <c>COLLABORATOR</c>, <c>CONTRIBUTOR</c>, <c>NONE</c>, or the field being
    /// absent - is somebody whose fork is not built.
    /// </summary>
    private static readonly HashSet<string> MemberAssociations =
        new(StringComparer.OrdinalIgnoreCase) { "MEMBER", "OWNER" };

    public static IEndpointRouteBuilder MapGitHubWebhookEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost(WebhookPath, async (
            HttpContext ctx,
            SystemSettingsService settings,
            GitHubWebhookQueue queue,
            GitHubWebhookBodyGate gate,
            GitHubHookAddressAllowList senders,
            ALDevToolbox.Services.Operations.MaintenanceModeState maintenance,
            ILoggerFactory loggerFactory,
            CancellationToken ct) =>
        {
            var log = loggerFactory.CreateLogger("ALDevToolbox.GitHubWebhook");

            // Only GitHub's published webhook addresses may deliver (#1201), and that
            // is decided before anything else: before the body is read and before a
            // large-body slot is taken, so a stranger costs one header parse however
            // many addresses it has. The address is the forwarded client address when
            // the proxy in front is trusted, else the connection's - which behind an
            // untrusted proxy is the proxy itself, hence the hint in the warning.
            var sender = ctx.Connection.RemoteIpAddress;
            switch (senders.Check(sender))
            {
                case GitHubHookAddressVerdict.Refused:
                    if (senders.ShouldWarnRefusal(sender, out var suppressed))
                    {
                        log.LogWarning(
                            "Refused a GitHub webhook delivery from {Sender}: not one of the addresses GitHub sends webhooks from ({Suppressed} more refused since the last warning). If every delivery is refused from the same address, it is probably the reverse proxy's: list the proxy in TRUSTED_PROXIES.",
                            sender?.ToString() ?? "unknown", suppressed);
                    }
                    return Results.Text("This address is not one GitHub sends webhooks from.", "text/plain", statusCode: 403);
                case GitHubHookAddressVerdict.NotLoaded:
                    if (senders.ShouldWarnUnloaded())
                    {
                        log.LogWarning(
                            "Accepting GitHub webhook deliveries from any address, {Sender} included: GitHub's webhook address ranges have not been loaded yet.",
                            sender?.ToString() ?? "unknown");
                    }
                    break;
            }

            // Every response writes a body. UseStatusCodePagesWithReExecute
            // re-runs the pipeline at GET /not-found for a bare 4xx, and for a
            // POST that re-execute comes back to the client as 400 - which would
            // turn "your signature is wrong" into "your request is malformed" in
            // GitHub's delivery log. Writing a body ourselves makes the
            // status-pages middleware skip the rewrite. Same reasoning as
            // McpEndpoints.
            var secret = await settings.ResolveGitHubWebhookSecretAsync(ct);
            if (secret is null && maintenance.IsActive)
            {
                // A restore loads system_settings' row after it creates the table, so
                // during one "no secret" may only mean "not loaded yet". GitHub resends
                // a 503 and never a 401, so the delivery is not lost (#1599).
                ctx.Response.Headers.RetryAfter = "60";
                return Results.Text("The site is being restored from a backup. Try again shortly.", "text/plain", statusCode: 503);
            }
            if (secret is null)
            {
                log.LogWarning("Refused a GitHub webhook delivery: no webhook secret is configured for this deployment.");
                return Results.Text("This deployment has no GitHub webhook secret configured.", "text/plain", statusCode: 401);
            }

            // Only a push is allowed past a megabyte, and only when it carries a
            // well-formed signature: anything else is refused below whatever its
            // size, so there is no reason to read 25 MB of it first. The body has
            // to be read before the signature can be checked, so a body that may
            // be past a megabyte - no declared length, or a larger one - takes a
            // slot at the gate, waits for one only briefly, and gets a deadline for
            // arriving (#1174). An ordinary push declares a smaller length and never
            // queues behind a stranger holding the slots, and one address holds at
            // most one slot, so filling them all takes as many addresses as slots.
            var signature = ctx.Request.Headers["X-Hub-Signature-256"].ToString();
            var eventName = ctx.Request.Headers["X-GitHub-Event"].ToString();
            var mayBeLarge = string.Equals(eventName, "push", StringComparison.OrdinalIgnoreCase)
                && IsWellFormedSignature(signature);
            var declared = ctx.Request.ContentLength;
            byte[]? body;
            IResult? refusal;
            if (mayBeLarge && (declared is null || declared > MaxRequestBodyBytes))
            {
                // The address the rate limiter partitions on: the forwarded client
                // address when the proxy in front is trusted, else the connection's.
                var source = ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown";
                if (!await gate.TryEnterAsync(source, ct))
                {
                    log.LogWarning(
                        "Refused a large push delivery from {Source}: no large-body slot is free for it.", source);
                    return Results.Text("Busy; the delivery will be requested again.", "text/plain", statusCode: 503);
                }
                try
                {
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    deadline.CancelAfter(gate.ReadDeadline);
                    (body, refusal) = await ReadBodyAsync(ctx.Request, MaxPushBodyBytes, deadline.Token);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    log.LogWarning(
                        "Refused a large push delivery: the body did not arrive within {Deadline}.", gate.ReadDeadline);
                    return TooSlow();
                }
                finally
                {
                    gate.Release(source);
                }
            }
            else
            {
                (body, refusal) = await ReadBodyAsync(ctx.Request, MaxRequestBodyBytes, ct);
            }
            if (refusal is not null) return refusal;
            if (body is null) return TooLarge();

            if (!SignatureMatches(secret, body, signature))
            {
                log.LogWarning("Refused a GitHub webhook delivery: the X-Hub-Signature-256 header did not match.");
                return Results.Text("The delivery signature did not match.", "text/plain", statusCode: 401);
            }

            var deliveryId = ctx.Request.Headers["X-GitHub-Delivery"].ToString();

            // GitHub sends a ping the moment the hook is saved, and shows the
            // answer to the operator. Answering it is how "did I paste the right
            // address and secret" gets a yes.
            if (string.Equals(eventName, "ping", StringComparison.OrdinalIgnoreCase))
            {
                log.LogInformation("GitHub webhook ping accepted (delivery {DeliveryId}).", deliveryId);
                return Results.Text("pong", "text/plain");
            }

            // A branch moved. Recorded, and built only by pipelines that build on
            // push: see "Branch watching" (#963) and "Building on push" (#1079) in
            // the design doc. A tag push, or a payload we cannot read, is 204.
            if (string.Equals(eventName, "push", StringComparison.OrdinalIgnoreCase))
            {
                var push = TryReadPush(body, deliveryId, log);
                if (push is null) return Results.NoContent();
                if (!queue.TryEnqueue(push))
                {
                    log.LogWarning(
                        "Refused a push delivery for {Repository} ({Branch}): the webhook queue is full.",
                        push.RepositoryFullName, push.Branch);
                    return Results.Text("Busy; the delivery will be requested again.", "text/plain", statusCode: 503);
                }
                log.LogInformation(
                    "Queued a push to {Repository} ({Branch} at {HeadSha}, installation {InstallationId}, delivery {DeliveryId}).",
                    push.RepositoryFullName, push.Branch, push.HeadSha, push.InstallationId, deliveryId);
                return Results.Text("Queued.", "text/plain", statusCode: 202);
            }

            if (!string.Equals(eventName, "pull_request", StringComparison.OrdinalIgnoreCase))
            {
                return Results.NoContent();
            }

            // A merged pull request is recorded for the branch it landed on (#963).
            // It is a closed pull request, so it never reaches the build path below.
            var merged = TryReadMergedPullRequest(body, deliveryId, log);
            if (merged is not null)
            {
                if (!queue.TryEnqueue(merged))
                {
                    log.LogWarning(
                        "Refused a merged pull-request delivery for {Repository}#{Number}: the webhook queue is full.",
                        merged.RepositoryFullName, merged.Number);
                    return Results.Text("Busy; the delivery will be requested again.", "text/plain", statusCode: 503);
                }
                log.LogInformation(
                    "Queued a merged pull request {Repository}#{Number} into {Branch} (delivery {DeliveryId}).",
                    merged.RepositoryFullName, merged.Number, merged.BaseBranch, deliveryId);
                return Results.Text("Queued.", "text/plain", statusCode: 202);
            }

            // Closed without merging: only followed up for the workbench's own pull
            // requests, so the Repositories list stops showing them as waiting (#1942).
            var closed = TryReadClosedPullRequest(body, deliveryId, log);
            if (closed is not null)
            {
                if (!queue.TryEnqueue(closed))
                {
                    log.LogWarning(
                        "Refused a closed pull-request delivery for {Repository}#{Number}: the webhook queue is full.",
                        closed.RepositoryFullName, closed.Number);
                    return Results.Text("Busy; the delivery will be requested again.", "text/plain", statusCode: 503);
                }
                log.LogInformation(
                    "Queued a closed pull request {Repository}#{Number} (delivery {DeliveryId}).",
                    closed.RepositoryFullName, closed.Number, deliveryId);
                return Results.Text("Queued.", "text/plain", statusCode: 202);
            }

            var job = TryReadPullRequest(body, deliveryId, log);
            if (job is null) return Results.NoContent();

            // A full channel means the workbench is already behind on builds.
            // Waiting here would hold GitHub's request open behind that backlog.
            // GitHub does not resend a 5xx by itself: the refusal stays in the
            // App's delivery log, and GitHubWebhookRecoveryScheduler asks GitHub
            // to send it again once the queue has room (#1121). The queue announces
            // the new head as part of queuing it, and only cancels the build for the
            // previous head once the job is really queued (#1264).
            if (!queue.TryEnqueuePullRequest(job))
            {
                log.LogWarning(
                    "Refused a pull-request delivery for {Repository}#{Number}: the build queue is full.",
                    job.RepositoryFullName, job.PullRequestNumber);
                return Results.Text("Busy; the delivery will be requested again.", "text/plain", statusCode: 503);
            }

            log.LogInformation(
                "Queued a pull-request build for {Repository}#{Number} at {HeadSha} (installation {InstallationId}, delivery {DeliveryId}).",
                job.RepositoryFullName, job.PullRequestNumber, job.HeadSha, job.InstallationId, deliveryId);
            return Results.Text("Queued.", "text/plain", statusCode: 202);
        })
        .AllowAnonymous()
        // There is no browser, no cookie and no antiforgery token in a webhook
        // delivery; the HMAC over the raw body is what authenticates it.
        .DisableAntiforgery()
        .RequireRateLimiting(WebhookRateLimitPolicy)
        .WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(MaxPushBodyBytes));

        return app;
    }

    /// <summary>
    /// Reads the whole body, or answers why it could not: 413 when it exceeds
    /// <paramref name="cap"/>, 408 when the server gave up on a body arriving below
    /// its minimum data rate. The signature is over the raw bytes, so the body has
    /// to be read once and hashed before it is parsed - there is no streaming
    /// shortcut here.
    /// </summary>
    private static async Task<(byte[]? Body, IResult? Refusal)> ReadBodyAsync(
        HttpRequest request, int cap, CancellationToken ct)
    {
        try
        {
            var body = await ReadBodyAsync(request.Body, request.ContentLength, cap, ct);
            return body is null ? (null, TooLarge()) : (body, null);
        }
        catch (BadHttpRequestException ex) when (ex.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            // The server's own limit tripped first; answer it the same way.
            return (null, TooLarge());
        }
        catch (BadHttpRequestException ex) when (ex.StatusCode == StatusCodes.Status408RequestTimeout)
        {
            // Kestrel's minimum request body data rate: the same verdict as our own
            // deadline, and a status GitHub's redelivery treats as worth resending.
            return (null, TooSlow());
        }
    }

    private static IResult TooLarge() =>
        Results.Text("The delivery body is too large.", "text/plain", statusCode: 413);

    private static IResult TooSlow() =>
        Results.Text("The delivery body arrived too slowly.", "text/plain", statusCode: 408);

    /// <summary>
    /// Reads <paramref name="body"/> to its end, or <see langword="null"/> when it
    /// declares or sends more than <paramref name="cap"/>.
    ///
    /// <para>The buffer starts small and doubles as bytes arrive, up to the declared
    /// length when there is one, rather than being allocated from that length up
    /// front: the length is only what the sender claimed, and before the signature
    /// is checked the sender may be anybody (#1174). A body that fills its declared
    /// length exactly is returned without a further copy.</para>
    /// </summary>
    internal static async Task<byte[]?> ReadBodyAsync(Stream body, long? declaredLength, int cap, CancellationToken ct)
    {
        if (declaredLength > cap) return null;

        // With no declared length, read one byte past the cap so "more than the
        // cap" can be told apart from "exactly the cap".
        var limit = declaredLength ?? (long)cap + 1;
        var buffer = new byte[(int)Math.Min(limit, InitialBodyBufferBytes)];
        var filled = 0;
        while (true)
        {
            if (filled == buffer.Length)
            {
                if (filled == limit) break;
                Array.Resize(ref buffer, (int)Math.Min(limit, (long)buffer.Length * 2));
            }
            var got = await body.ReadAsync(buffer.AsMemory(filled), ct);
            if (got == 0) break;
            filled += got;
        }

        if (filled > cap) return null;
        return filled == buffer.Length ? buffer : buffer[..filled];
    }

    /// <summary>Whether <paramref name="signature"/> has the shape of GitHub's header, <c>sha256=</c> and 64 hex digits.</summary>
    internal static bool IsWellFormedSignature(string? signature) =>
        signature is { Length: 71 }
        && signature.StartsWith("sha256=", StringComparison.OrdinalIgnoreCase)
        && !signature.AsSpan(7).ContainsAnyExcept("0123456789abcdefABCDEF");

    /// <summary>
    /// Whether <paramref name="signature"/> is GitHub's <c>sha256=&lt;hex&gt;</c>
    /// HMAC of <paramref name="body"/> under <paramref name="secret"/>, compared in
    /// constant time.
    ///
    /// <para>Internal so the endpoint's own tests can mint a valid header rather
    /// than reimplementing the rule they are meant to be checking.</para>
    /// </summary>
    internal static bool SignatureMatches(string secret, byte[] body, string? signature)
    {
        const string Prefix = "sha256=";
        if (string.IsNullOrEmpty(signature)) return false;
        if (!signature.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase)) return false;

        var hex = signature[Prefix.Length..];
        byte[] provided;
        try
        {
            provided = Convert.FromHexString(hex);
        }
        catch (FormatException)
        {
            return false;
        }

        var expected = HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), body);
        return CryptographicOperations.FixedTimeEquals(expected, provided);
    }

    /// <summary>The header value a delivery signed with <paramref name="secret"/> carries. Test seam.</summary>
    internal static string SignatureHeader(string secret, byte[] body) =>
        "sha256=" + Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), body));

    /// <summary>
    /// Pulls the fields a build needs out of a <c>pull_request</c> payload, or
    /// <see langword="null"/> when the action is not one we build or the payload
    /// is missing something. A payload we cannot read is not an error worth a 4xx:
    /// GitHub would retry it forever, and there is nothing on our side to fix.
    /// </summary>
    private static GitHubPullRequestJob? TryReadPullRequest(byte[] body, string deliveryId, ILogger log)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;

            var action = Text(root, "action");
            // A pull request moved onto another base branch is built again: whether it
            // is built at all, and against what, can depend on the branch it goes into.
            var retargeted = string.Equals(action, "edited", StringComparison.OrdinalIgnoreCase)
                             && root.TryGetProperty("changes", out var changes)
                             && changes.ValueKind == JsonValueKind.Object
                             && changes.TryGetProperty("base", out _);
            if (action is null || !(BuildableActions.Contains(action) || retargeted)) return null;

            if (!root.TryGetProperty("installation", out var installation)
                || !installation.TryGetProperty("id", out var installationId)
                || !installationId.TryGetInt64(out var installationIdValue))
            {
                log.LogWarning("A pull_request delivery ({DeliveryId}) named no installation; nothing to act for.", deliveryId);
                return null;
            }

            if (!root.TryGetProperty("repository", out var repository)
                || !root.TryGetProperty("pull_request", out var pullRequest))
            {
                return null;
            }

            var fullName = Text(repository, "full_name");
            var cloneUrl = Text(repository, "clone_url");
            var number = pullRequest.TryGetProperty("number", out var n) && n.TryGetInt32(out var numberValue)
                ? numberValue : 0;
            var head = pullRequest.TryGetProperty("head", out var h) ? h : default;
            var baseRef = pullRequest.TryGetProperty("base", out var b) ? Text(b, "ref") : null;
            var headSha = head.ValueKind == JsonValueKind.Object ? Text(head, "sha") : null;
            var headRef = head.ValueKind == JsonValueKind.Object ? Text(head, "ref") : null;

            if (fullName is null || cloneUrl is null || headSha is null || headRef is null || number <= 0)
            {
                log.LogWarning("A pull_request delivery ({DeliveryId}) was missing fields the build needs.", deliveryId);
                return null;
            }

            // A pull request whose head lives in another repository is a fork
            // pull request. Building one blindly would clone and compile a
            // stranger's code on the customer's own installation token, on a
            // machine holding that organisation's symbols - anybody on GitHub can
            // open such a pull request. So a fork is built only when GitHub says
            // its author is a member or owner of the organisation *and* the fork
            // is that person's own; the worker then asks GitHub the membership
            // question again with the installation token before anything is
            // cloned. See .design/github-integration-phase2.md (#627).
            var headRepository = head.ValueKind == JsonValueKind.Object
                && head.TryGetProperty("repo", out var repoElement)
                    ? repoElement : default;
            var headFullName = Text(headRepository, "full_name");
            var headOwner = headRepository.ValueKind == JsonValueKind.Object
                && headRepository.TryGetProperty("owner", out var ownerElement)
                    ? Text(ownerElement, "login") : null;
            var authorLogin = pullRequest.TryGetProperty("user", out var userElement)
                ? Text(userElement, "login") : null;
            var association = Text(pullRequest, "author_association");

            var isMemberFork = false;
            if (headFullName is null)
            {
                log.LogWarning(
                    "A pull_request delivery ({DeliveryId}) named no head repository; not built.", deliveryId);
                return null;
            }

            if (!string.Equals(headFullName, fullName, StringComparison.OrdinalIgnoreCase))
            {
                // GitHub's own verdict on who the author is to the repository.
                // MEMBER and OWNER are the two that mean "inside the
                // organisation"; CONTRIBUTOR, COLLABORATOR, FIRST_TIME_CONTRIBUTOR
                // and NONE are not, and a missing field is read as NONE.
                if (!MemberAssociations.Contains(association ?? string.Empty))
                {
                    log.LogInformation(
                        "A pull request on {Repository} ({DeliveryId}) comes from a fork ({HeadRepository}) opened by somebody who is not a member of the organisation; not built.",
                        fullName, deliveryId, headFullName);
                    return null;
                }

                // The fork has to be the author's own. A fork's owner can hand
                // push rights to anyone, so a member opening a pull request from
                // a third party's fork is still somebody else's code arriving
                // under a member's name.
                if (authorLogin is null
                    || headOwner is null
                    || !string.Equals(headOwner, authorLogin, StringComparison.OrdinalIgnoreCase))
                {
                    log.LogInformation(
                        "A pull request on {Repository} ({DeliveryId}) comes from a fork owned by {ForkOwner}, not by its author {Author}; not built.",
                        fullName, deliveryId, headOwner ?? "unknown", authorLogin ?? "unknown");
                    return null;
                }

                isMemberFork = true;
                log.LogInformation(
                    "A pull request on {Repository} ({DeliveryId}) comes from the author's own fork and GitHub reports {Author} as a member of the organisation; the build worker confirms that with GitHub before cloning.",
                    fullName, deliveryId, authorLogin);
            }

            // The SHA and the branch name go on a git command line, so they are
            // checked against what git can name before they get there rather than
            // trusted because GitHub sent them.
            if (!HeadShaRegex.IsMatch(headSha) || !IsSafeRef(headRef))
            {
                log.LogWarning(
                    "A pull_request delivery ({DeliveryId}) named a commit or branch git could not be asked for.",
                    deliveryId);
                return null;
            }

            return new GitHubPullRequestJob(
                InstallationId: installationIdValue,
                RepositoryFullName: fullName,
                CloneUrl: cloneUrl,
                PullRequestNumber: number,
                HeadSha: headSha,
                HeadRef: headRef,
                BaseRef: baseRef ?? string.Empty,
                DeliveryId: deliveryId,
                DefaultBranch: Text(repository, "default_branch") ?? string.Empty,
                AuthorLogin: authorLogin ?? string.Empty,
                IsMemberFork: isMemberFork,
                // Moves forward with every push to the pull request, so the queue can
                // tell which of two deliveries is newer whichever arrived first (#1120).
                UpdatedAt: Text(pullRequest, "updated_at") is { } updated
                           && DateTimeOffset.TryParse(updated, System.Globalization.CultureInfo.InvariantCulture,
                               System.Globalization.DateTimeStyles.None, out var updatedAt)
                    ? updatedAt
                    : null,
                // Opened or reopened changes how many are open on the Repositories list (#1944).
                IsOpened: !string.Equals(action, "synchronize", StringComparison.OrdinalIgnoreCase) && !retargeted,
                IsRetarget: retargeted);
        }
        catch (JsonException ex)
        {
            log.LogWarning(ex, "A GitHub webhook delivery ({DeliveryId}) carried a body that is not JSON.", deliveryId);
            return null;
        }
    }

    /// <summary>The prefix of a branch ref in a push payload. Anything else (tags, notes) is ignored.</summary>
    private const string BranchRefPrefix = "refs/heads/";

    /// <summary>How many of a push's commits are kept; GitHub itself lists at most twenty.</summary>
    internal const int KeptPushCommits = 10;

    /// <summary>
    /// Most changed paths a push job carries for the worker to judge. A push that
    /// touched more is built without asking: the list would only be held in the queue to
    /// answer a question that almost certainly comes out "it changed an extension".
    /// </summary>
    internal const int MaxKeptPushPaths = 1000;

    /// <summary>
    /// A push payload listing this many commits or more is not trusted to name every
    /// file the push touched. GitHub caps the list (at twenty in places, higher in
    /// others); the lowest cap is used, since a needless build costs less than a missed one.
    /// </summary>
    internal const int ListedPushCommitLimit = 20;

    /// <summary>A commit message or title is stored for a one-line summary, not as an archive.</summary>
    private const int MaxMessageLength = 500;

    /// <summary>
    /// Reads a <c>push</c> payload into a job, or <see langword="null"/> when it is
    /// not a branch push or is missing something. A tag push is not an error: it is
    /// simply not a branch moving, so it is answered 204 like any event we do not
    /// act on.
    /// </summary>
    internal static GitHubPushJob? TryReadPush(byte[] body, string deliveryId, ILogger log)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;

            var reference = Text(root, "ref");
            if (reference is null || !reference.StartsWith(BranchRefPrefix, StringComparison.Ordinal))
            {
                // refs/tags/..., or no ref at all.
                return null;
            }
            var branch = reference[BranchRefPrefix.Length..];

            if (!TryInstallationId(root, out var installationId))
            {
                log.LogWarning("A push delivery ({DeliveryId}) named no installation; nothing to act for.", deliveryId);
                return null;
            }

            if (!root.TryGetProperty("repository", out var repository)) return null;
            var fullName = Text(repository, "full_name");
            var cloneUrl = Text(repository, "clone_url");
            var defaultBranch = Text(repository, "default_branch") ?? Text(repository, "master_branch") ?? string.Empty;

            var deleted = Bool(root, "deleted");
            var forced = Bool(root, "forced");
            var before = Text(root, "before") ?? string.Empty;
            // A delete names the all-zero object as "after"; the commit the branch
            // last pointed at is "before", and that is the one worth keeping.
            var headSha = deleted ? before : Text(root, "after");

            if (fullName is null || cloneUrl is null || headSha is null)
            {
                log.LogWarning("A push delivery ({DeliveryId}) was missing fields a branch head needs.", deliveryId);
                return null;
            }

            // Stored and compared, and handed to git by a build on push (#1079),
            // so held to the same shape as everything else from a webhook: a full
            // object id, and a branch name the pipeline editor would also accept.
            if (!FullShaRegex.IsMatch(headSha) || !GitBranchName.IsValid(branch))
            {
                log.LogWarning(
                    "A push delivery ({DeliveryId}) named a commit or branch the workbench does not store.", deliveryId);
                return null;
            }

            var pusher = root.TryGetProperty("pusher", out var pusherElement) ? Text(pusherElement, "name") : null;
            if (pusher is null && root.TryGetProperty("sender", out var sender)) pusher = Text(sender, "login");

            var commits = new List<GitHubPushCommit>();
            // Every path the push's commits added, changed or removed, or null as soon
            // as the payload cannot vouch for the whole push: no commits listed (a new
            // branch at an existing commit), a commit without its file lists, or a list
            // that may have been cut short.
            HashSet<string>? paths = new(StringComparer.Ordinal);
            if (root.TryGetProperty("commits", out var commitArray) && commitArray.ValueKind == JsonValueKind.Array)
            {
                foreach (var commit in commitArray.EnumerateArray())
                {
                    if (paths is not null && !TryAddPaths(commit, paths)) paths = null;
                    var id = Text(commit, "id");
                    if (id is null || !FullShaRegex.IsMatch(id)) continue;
                    commits.Add(new GitHubPushCommit(id.ToLowerInvariant(), Clip(Text(commit, "message") ?? string.Empty)));
                }
                if (commitArray.GetArrayLength() is 0 or >= ListedPushCommitLimit) paths = null;
            }
            else
            {
                paths = null;
            }

            // repository.pushed_at is a Unix timestamp on push deliveries (and an
            // ISO string on every other event); a payload without it keeps the
            // arrival time, which is seconds away.
            var pushedAt = repository.TryGetProperty("pushed_at", out var pushedElement)
                           && pushedElement.ValueKind == JsonValueKind.Number
                           && pushedElement.TryGetInt64(out var unix)
                ? DateTimeOffset.FromUnixTimeSeconds(unix).UtcDateTime
                : DateTime.UtcNow;

            return new GitHubPushJob(
                InstallationId: installationId,
                RepositoryFullName: fullName,
                CloneUrl: cloneUrl,
                DeliveryId: deliveryId,
                Branch: branch,
                HeadSha: headSha.ToLowerInvariant(),
                BeforeSha: before.ToLowerInvariant(),
                DefaultBranch: defaultBranch,
                PusherLogin: pusher ?? string.Empty,
                Forced: forced,
                Deleted: deleted,
                PushedAt: pushedAt,
                CommitCount: commits.Count,
                Commits: commits.TakeLast(KeptPushCommits).ToList(),
                ChangedPaths: paths is null || paths.Count > MaxKeptPushPaths ? null : paths.Order(StringComparer.Ordinal).ToList());
        }
        catch (JsonException ex)
        {
            log.LogWarning(ex, "A GitHub webhook delivery ({DeliveryId}) carried a body that is not JSON.", deliveryId);
            return null;
        }
    }

    /// <summary>
    /// Adds the paths <paramref name="commit"/> added, changed and removed to
    /// <paramref name="paths"/>. False when any of the three lists is missing.
    /// </summary>
    private static bool TryAddPaths(JsonElement commit, HashSet<string> paths)
    {
        foreach (var list in (string[])["added", "modified", "removed"])
        {
            if (!commit.TryGetProperty(list, out var array) || array.ValueKind != JsonValueKind.Array) return false;
            foreach (var path in array.EnumerateArray())
            {
                if (path.ValueKind != JsonValueKind.String) return false;
                paths.Add(path.GetString()!);
            }
        }
        return true;
    }

    /// <summary>
    /// Reads a <c>pull_request</c> payload whose action is <c>closed</c> with
    /// <c>merged: true</c>, or <see langword="null"/> for anything else. A pull
    /// request closed without merging is not recorded: nothing landed.
    ///
    /// <para>There is no fork check here, unlike the build path: nothing about a
    /// merged pull request is cloned or run, and whatever merged is in the
    /// repository now regardless of where it was written.</para>
    /// </summary>
    internal static GitHubMergedPullRequestJob? TryReadMergedPullRequest(byte[] body, string deliveryId, ILogger log)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;

            if (!string.Equals(Text(root, "action"), "closed", StringComparison.OrdinalIgnoreCase)) return null;
            if (!root.TryGetProperty("pull_request", out var pullRequest) || !Bool(pullRequest, "merged")) return null;

            if (!TryInstallationId(root, out var installationId))
            {
                log.LogWarning("A merged pull_request delivery ({DeliveryId}) named no installation; nothing to act for.", deliveryId);
                return null;
            }
            if (!root.TryGetProperty("repository", out var repository)) return null;

            var fullName = Text(repository, "full_name");
            var cloneUrl = Text(repository, "clone_url");
            var number = pullRequest.TryGetProperty("number", out var n) && n.TryGetInt32(out var numberValue)
                ? numberValue : 0;
            var baseRef = pullRequest.TryGetProperty("base", out var b) ? Text(b, "ref") : null;
            var mergeSha = Text(pullRequest, "merge_commit_sha") ?? string.Empty;
            var author = pullRequest.TryGetProperty("user", out var user) ? Text(user, "login") : null;
            var mergedAt = Text(pullRequest, "merged_at") is { } stamp
                           && DateTimeOffset.TryParse(stamp, System.Globalization.CultureInfo.InvariantCulture,
                               System.Globalization.DateTimeStyles.None, out var parsed)
                ? parsed.UtcDateTime
                : DateTime.UtcNow;

            if (fullName is null || cloneUrl is null || baseRef is null || number <= 0 || !GitBranchName.IsValid(baseRef))
            {
                log.LogWarning("A merged pull_request delivery ({DeliveryId}) was missing fields the record needs.", deliveryId);
                return null;
            }
            if (!FullShaRegex.IsMatch(mergeSha)) mergeSha = string.Empty;

            return new GitHubMergedPullRequestJob(
                InstallationId: installationId,
                RepositoryFullName: fullName,
                CloneUrl: cloneUrl,
                DeliveryId: deliveryId,
                Number: number,
                Title: Clip(Text(pullRequest, "title") ?? string.Empty),
                BaseBranch: baseRef,
                MergeSha: mergeSha.ToLowerInvariant(),
                MergedAt: mergedAt,
                AuthorLogin: author ?? string.Empty);
        }
        catch (JsonException)
        {
            // Not logged here: the build path reads the same body next and says so once.
            return null;
        }
    }

    /// <summary>
    /// Reads a <c>pull_request</c> payload whose action is <c>closed</c> with
    /// <c>merged: false</c>, or <see langword="null"/> for anything else.
    /// </summary>
    internal static GitHubClosedPullRequestJob? TryReadClosedPullRequest(byte[] body, string deliveryId, ILogger log)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;

            if (!string.Equals(Text(root, "action"), "closed", StringComparison.OrdinalIgnoreCase)) return null;
            if (!root.TryGetProperty("pull_request", out var pullRequest) || Bool(pullRequest, "merged")) return null;

            if (!TryInstallationId(root, out var installationId))
            {
                log.LogWarning("A closed pull_request delivery ({DeliveryId}) named no installation; nothing to act for.", deliveryId);
                return null;
            }
            if (!root.TryGetProperty("repository", out var repository)) return null;

            var fullName = Text(repository, "full_name");
            var cloneUrl = Text(repository, "clone_url");
            var number = pullRequest.TryGetProperty("number", out var n) && n.TryGetInt32(out var numberValue)
                ? numberValue : 0;
            if (fullName is null || cloneUrl is null || number <= 0)
            {
                log.LogWarning("A closed pull_request delivery ({DeliveryId}) was missing fields the follow-up needs.", deliveryId);
                return null;
            }

            return new GitHubClosedPullRequestJob(installationId, fullName, cloneUrl, deliveryId, number);
        }
        catch (JsonException)
        {
            // Not logged here: the build path reads the same body next and says so once.
            return null;
        }
    }

    private static string Clip(string text) => text.Length > MaxMessageLength ? text[..MaxMessageLength] : text;

    private static bool TryInstallationId(JsonElement root, out long installationId)
    {
        installationId = 0;
        return root.TryGetProperty("installation", out var installation)
               && installation.ValueKind == JsonValueKind.Object
               && installation.TryGetProperty("id", out var id)
               && id.TryGetInt64(out installationId);
    }

    private static bool Bool(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty(property, out var value)
        && value.ValueKind == JsonValueKind.True;

    /// <summary>A full SHA-1 object id. A push names whole commits, never abbreviations.</summary>
    private static readonly System.Text.RegularExpressions.Regex FullShaRegex =
        new("^[0-9a-fA-F]{40}$", System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>A git object name: hex, and between an abbreviated and a full SHA-1.</summary>
    private static readonly System.Text.RegularExpressions.Regex HeadShaRegex =
        new("^[0-9a-fA-F]{7,40}$", System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>
    /// Whether <paramref name="headRef"/> is a branch name safe to hand to git.
    /// Deliberately narrower than git's own rules: anything outside
    /// <c>A-Z a-z 0-9 . _ / -</c>, and any name starting with a dash (which git
    /// would read as an option), is refused rather than escaped.
    /// </summary>
    private static bool IsSafeRef(string headRef) =>
        headRef.Length > 0
        && headRef[0] != '-'
        && headRef.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '/' or '-');

    private static string? Text(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty(property, out var value)
        && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}
