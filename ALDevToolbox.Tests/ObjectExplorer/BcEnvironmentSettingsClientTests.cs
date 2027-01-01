using System.Net;
using ALDevToolbox.Services.ObjectExplorer.Bc;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;

namespace ALDevToolbox.Tests.ObjectExplorer;

/// <summary>
/// The environment-settings writes, which all land in a <em>customer's</em> tenant. What
/// is pinned here is the shape of what goes over the wire — a wrong field name on a write
/// is not something a read-back would catch — plus the refusal wording, which is keyed on
/// Microsoft's error codes rather than on their prose.
/// See <c>.design/saas-delivery.md</c>.
/// </summary>
public sealed class BcEnvironmentSettingsClientTests
{
    private const string Token = "tok";
    private const string Family = "BusinessCentral";
    private const string Environment = "Production";

    private sealed class RecordingHandler : HttpMessageHandler
    {
        private readonly HttpStatusCode _status;
        private readonly string _body;
        public RecordingHandler(HttpStatusCode status = HttpStatusCode.OK, string body = "{}")
        { _status = status; _body = body; }

        public HttpMethod? Method { get; private set; }
        public Uri? Url { get; private set; }
        public string? Body { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Method = request.Method;
            Url = request.RequestUri;
            if (request.Content is not null) Body = await request.Content.ReadAsStringAsync(ct);
            return new HttpResponseMessage(_status) { Content = new StringContent(_body) };
        }
    }

    private sealed class StubFactory : IHttpClientFactory
    {
        private readonly HttpMessageHandler _handler;
        public StubFactory(HttpMessageHandler handler) { _handler = handler; }
        public HttpClient CreateClient(string name) => new(_handler, disposeHandler: false);
    }

    private static (BcAdminClient Client, RecordingHandler Handler) Client(
        HttpStatusCode status = HttpStatusCode.OK, string body = "{}")
    {
        var handler = new RecordingHandler(status, body);
        return (new BcAdminClient(new StubFactory(handler), NullLogger<BcAdminClient>.Instance), handler);
    }

    [Fact]
    public async Task The_cadence_write_puts_the_value_to_the_cadence_endpoint()
    {
        var (client, handler) = Client();

        await client.SetAppUpdateCadenceAsync(Token, Family, Environment, BcAppUpdateCadence.DuringMajorUpgrade);

        handler.Method.Should().Be(HttpMethod.Put);
        handler.Url!.AbsolutePath.Should().EndWith("/environments/Production/settings/appSourceAppsUpdateCadence");
        handler.Body.Should().Contain("\"value\":\"DuringMajorUpgrade\"");
    }

    [Fact]
    public async Task The_m365_write_posts_the_flag_as_a_string()
    {
        var (client, handler) = Client();

        await client.SetM365AccessAsync(Token, Family, Environment, enabled: true);

        handler.Method.Should().Be(HttpMethod.Post);
        handler.Url!.AbsolutePath.Should().EndWith("/settings/accesswithm365licenses");
        handler.Body.Should().Contain("\"enabled\":\"true\"", "the documented body sends the boolean as text");
    }

    [Fact]
    public async Task Reading_m365_access_parses_the_flag_whatever_its_form()
    {
        var (jsonClient, _) = Client(body: """{"enabled": true}""");
        (await jsonClient.GetM365AccessAsync(Token, Family, Environment)).Should().BeTrue();

        var (stringClient, _) = Client(body: """{"enabled": "false"}""");
        (await stringClient.GetM365AccessAsync(Token, Family, Environment)).Should().BeFalse();

        var (emptyClient, _) = Client(body: "{}");
        (await emptyClient.GetM365AccessAsync(Token, Family, Environment)).Should().BeNull(
            "an environment too old to support it says nothing, which is not the same as 'off'");
    }

    [Fact]
    public async Task The_target_version_write_patches_that_version_and_selects_it()
    {
        var (client, handler) = Client();

        await client.SelectTargetVersionAsync(Token, Family, Environment, "27.6", "GA");

        handler.Method.Should().Be(HttpMethod.Patch);
        handler.Url!.AbsolutePath.Should().EndWith("/environments/Production/updates/27.6");
        handler.Body.Should().Contain("\"selected\":true").And.Contain("\"targetVersionType\":\"GA\"");
    }

    [Fact]
    public async Task The_target_version_write_omits_a_type_it_was_not_given()
    {
        var (client, handler) = Client();

        await client.SelectTargetVersionAsync(Token, Family, Environment, "27.6", null);

        handler.Body.Should().NotContain("targetVersionType",
            "the API defaults it to GA, and sending an empty one would be a different request");
        handler.Body.Should().NotContain("scheduleDetails",
            "a version pick that carries no date must leave the customer's slot alone");
    }

    [Fact]
    public async Task The_date_write_sends_the_moment_in_utc_and_the_window_flag_as_a_boolean()
    {
        var (client, handler) = Client();

        await client.SelectTargetVersionAsync(
            Token, Family, Environment, "27.6", "GA",
            new DateTimeOffset(2026, 10, 29, 3, 0, 0, TimeSpan.FromHours(1)), ignoreUpdateWindow: true);

        handler.Method.Should().Be(HttpMethod.Patch);
        // Asserted as one nested block: at the top level Business Central answers 200 and
        // ignores both fields, which is how a date move once failed without an error.
        handler.Body.Should().Contain(
            "\"scheduleDetails\":{\"selectedDateTime\":\"2026-10-29T02:00:00Z\",\"ignoreUpdateWindow\":true}",
            "the date travels in UTC inside scheduleDetails, with the window flag as a real boolean beside it");
    }

    [Fact]
    public async Task ListTimezones_reads_the_ids_the_window_write_accepts()
    {
        const string body = """
        { "value": [
            { "id": "Romance Standard Time", "displayName": "(UTC+01:00) Brussels, Copenhagen, Madrid, Paris",
              "currentUtcOffset": "+01:00", "supportsDaylightSavingTime": true, "isCurrentlyDaylightSavingTime": true },
            { "id": "UTC", "displayName": "(UTC) Coordinated Universal Time", "currentUtcOffset": "+00:00" }
        ] }
        """;
        var (client, handler) = Client(body: body);

        var zones = await client.ListTimezonesAsync(Token);

        handler.Url!.AbsolutePath.Should().EndWith("/applications/settings/timezones");
        zones.Should().HaveCount(2);
        zones[0].Id.Should().Be("Romance Standard Time");
        zones[0].DisplayName.Should().Contain("Copenhagen");
    }

    [Fact]
    public void Timezone_parsing_tolerates_an_empty_or_malformed_envelope()
    {
        BcAdminClient.ParseTimezones("""{ "value": [] }""").Should().BeEmpty();
        BcAdminClient.ParseTimezones("{}").Should().BeEmpty();
        BcAdminClient.ParseTimezones("").Should().BeEmpty();
        var act = () => BcAdminClient.ParseTimezones("<html>502</html>");
        act.Should().Throw<BcApiException>();
    }

    [Theory]
    [InlineData("environmentNotFound", "no longer has this environment")]
    [InlineData("applicationTypeDoesNotExist", "application family")]
    public void A_refused_write_is_described_by_its_code(string code, string expected)
    {
        var body = $$"""{"code":"{{code}}","message":"Localized prose."}""";

        var message = BcAdminClient.DescribeSettingsFailure(HttpStatusCode.BadRequest, body, "setting the app update cadence");

        message.Should().Contain(expected);
        message.Should().NotContain(code, "the wire code is not what a consultant reads");
    }

    /// <summary>
    /// The recovery goes to the environment's own <c>recover</c> route and carries no
    /// body: the environment is named by the route and everything else is Microsoft's to
    /// decide.
    /// </summary>
    [Fact]
    public async Task The_recover_write_posts_to_the_recover_route_with_no_body()
    {
        var (client, handler) = Client(HttpStatusCode.Accepted,
            """{"id":"1f8f","type":"recover","status":"scheduled"}""");

        await client.RecoverEnvironmentAsync(Token, Family, "JLE-260911110359");

        handler.Method.Should().Be(HttpMethod.Post);
        handler.Url!.AbsolutePath.Should().EndWith("/environments/JLE-260911110359/recover");
        handler.Body.Should().BeNull();
    }

    /// <summary>
    /// Microsoft's two refusals for this endpoint are different situations with different
    /// next steps, so a consultant is told which - never the wire code.
    /// </summary>
    [Theory]
    [InlineData("deletedEnvironmentRecoveryInProgress", "already bringing this environment back")]
    [InlineData("invalidStatusCannotRecoverDeletedEnvironment", "in the state it is in now")]
    [InlineData("environmentNotFound", "no longer has this environment")]
    public async Task A_refused_recovery_is_described_by_its_code(string code, string expected)
    {
        var (client, _) = Client(HttpStatusCode.BadRequest, $$"""{"code":"{{code}}","message":"Localized prose."}""");

        var act = () => client.RecoverEnvironmentAsync(Token, Family, "JLE-260911110359");

        var thrown = (await act.Should().ThrowAsync<BcApiException>()).Which;
        thrown.Message.Should().Contain(expected);
        thrown.Message.Should().NotContain(code, "the wire code is not what a consultant reads");
    }

    // ── Copying an environment ────────────────────────────────────────────

    /// <summary>
    /// The copy is a POST on the <em>source</em> environment's own route, and the body
    /// carries only what the new environment is: its name and its type. The source is
    /// named by the route and must never be repeated in the body.
    /// </summary>
    [Fact]
    public async Task The_copy_write_posts_the_new_name_and_type_to_the_sources_copy_route()
    {
        var (client, handler) = Client(HttpStatusCode.Accepted,
            """{"id":"1f8f","type":"copy","status":"scheduled","environmentName":"CRONUS-Test"}""");

        var copy = await client.CopyEnvironmentAsync(
            Token, Family, Environment, "CRONUS-Test", BcEnvironmentTypes.Sandbox);

        handler.Method.Should().Be(HttpMethod.Post);
        handler.Url!.AbsolutePath.Should().EndWith("/environments/Production/copy");
        handler.Body.Should().Contain("\"environmentName\":\"CRONUS-Test\"").And.Contain("\"type\":\"Sandbox\"");
        handler.Body.Should().NotContain("sourceEnvironmentName", "the source is the route, not the body");
        copy.OperationId.Should().Be("1f8f");
        copy.Status.Should().Be("scheduled");
    }

    /// <summary>
    /// The copy has been accepted by the time the body is read, so a body we can't make
    /// sense of costs the caller an operation id and never the write.
    /// </summary>
    [Fact]
    public async Task A_copy_whose_answer_cannot_be_read_still_counts_as_asked_for()
    {
        var (client, _) = Client(HttpStatusCode.Accepted, "<html>gateway</html>");

        var copy = await client.CopyEnvironmentAsync(
            Token, Family, Environment, "CRONUS-Test", BcEnvironmentTypes.Sandbox);

        copy.OperationId.Should().BeNull();
        copy.Status.Should().BeNull();
    }

    [Fact]
    public async Task A_copy_needs_a_type_business_central_recognises()
    {
        var (client, handler) = Client();

        var act = () => client.CopyEnvironmentAsync(Token, Family, Environment, "CRONUS-Test", "Staging");

        await act.Should().ThrowAsync<ArgumentException>();
        handler.Url.Should().BeNull("nothing reached the customer's tenant");
    }

    /// <summary>
    /// Each code Microsoft documents for this endpoint is a different situation with a
    /// different next step - a name already taken is not a tenant out of licences - so a
    /// consultant is told which. Never the wire code.
    /// </summary>
    [Theory]
    [InlineData("resourceExists", "already exists")]
    [InlineData("environmentNameNotValid", "Start with a letter")]
    [InlineData("maximumNumberOfEnvironmentsAllowedReached", "as many environments as their licences allow")]
    [InlineData("maximumStorageCapacityUsageReached", "no room left")]
    [InlineData("tenantAlreadyProvisioning", "already creating an environment")]
    [InlineData("environmentNotFound", "no longer has the environment you're copying")]
    [InlineData("conflictingDeveloperExtensions", "clash")]
    public async Task A_refused_copy_is_described_by_its_code(string code, string expected)
    {
        var (client, _) = Client(HttpStatusCode.BadRequest, $$"""{"code":"{{code}}","message":"Localized prose."}""");

        var act = () => client.CopyEnvironmentAsync(
            Token, Family, Environment, "CRONUS-Test", BcEnvironmentTypes.Sandbox);

        var thrown = (await act.Should().ThrowAsync<BcApiException>()).Which;
        thrown.Message.Should().Contain(expected);
        thrown.Message.Should().NotContain(code, "the wire code is not what a consultant reads");
    }

    [Fact]
    public async Task A_copy_refused_for_a_reason_microsoft_has_not_documented_still_says_what_was_asked()
    {
        var (client, _) = Client(HttpStatusCode.BadRequest, """{"code":"somethingNew","message":"Boom."}""");

        var act = () => client.CopyEnvironmentAsync(
            Token, Family, Environment, "CRONUS-Test", BcEnvironmentTypes.Sandbox);

        (await act.Should().ThrowAsync<BcApiException>())
            .Which.Message.Should().Contain("copying the environment").And.Contain("Boom.");
    }

    // ── Matching production (#1837) ───────────────────────────────────────

    [Fact]
    public async Task The_production_match_posts_to_the_sandboxes_route_with_no_body_and_reads_the_operation()
    {
        var (client, handler) = Client(HttpStatusCode.Accepted,
            """{"id":"3f2a6b1e-6c1d-4a63-9b2e-0d6f9a1c2b3d","type":"moveToProductionDatabaseConfiguration","status":"scheduled","parameters":null}""");

        var started = await client.MatchProductionConfigurationAsync(Token, Family, "CRONUS-Test");

        handler.Method.Should().Be(HttpMethod.Post);
        handler.Url!.AbsolutePath.Should().EndWith("/environments/CRONUS-Test/matchProductionConfiguration");
        handler.Body.Should().BeNull("the environment is named by the route, and the duration is Microsoft's");
        started.Should().Be(new BcProductionMatchStart("3f2a6b1e-6c1d-4a63-9b2e-0d6f9a1c2b3d", "scheduled"));
    }

    [Theory]
    [InlineData("invalidTenantLicense", "no paid Business Central licence")]
    [InlineData("productionConfigurationNotEligible", "Only an active sandbox")]
    [InlineData("productionConfigurationAlreadyActive", "already has the production configuration")]
    [InlineData("productionConfigurationMonthlyLimitReached", "every request")]
    [InlineData("productionConfigurationQuotaCheckUnavailable", "Try again in a few minutes")]
    [InlineData("productionConfigurationOutcomeUnknown", "Check the Operations tab")]
    [InlineData("environmentNotFound", "no longer has this environment")]
    public async Task A_refused_production_match_is_described_by_its_code(string code, string expected)
    {
        var (client, _) = Client(HttpStatusCode.BadRequest, $$"""{"code":"{{code}}","message":"Localized prose."}""");

        var act = () => client.MatchProductionConfigurationAsync(Token, Family, "CRONUS-Test");

        var thrown = (await act.Should().ThrowAsync<BcApiException>()).Which;
        thrown.Message.Should().Contain(expected);
        thrown.Message.Should().NotContain(code, "the wire code is not what a consultant reads");
    }

    [Fact]
    public async Task The_production_match_allowance_is_read_from_the_metrics_route()
    {
        var (client, handler) = Client(HttpStatusCode.OK, """
            {"requestsPerMonth":3,"requestsUsedThisMonth":1,"requestsRemainingThisMonth":2,
             "resetsAtUtc":"2027-02-01T00:00:00Z","canMatchProductionConfiguration":true,
             "blockedReason":null,"durationInHours":72}
            """);

        var metrics = await client.GetProductionMatchMetricsAsync(Token, Family, "CRONUS-Test");

        handler.Method.Should().Be(HttpMethod.Get);
        handler.Url!.AbsolutePath.Should().EndWith("/environments/CRONUS-Test/matchProductionConfiguration/metrics");
        metrics.Should().Be(new BcProductionMatchMetrics(
            3, 2, new DateTimeOffset(2027, 2, 1, 0, 0, 0, TimeSpan.Zero), true, null, 72));
        metrics.BlockedSentence("CRONUS-Test").Should().BeNull();
    }

    [Theory]
    [InlineData("MonthlyLimitReached", "every request")]
    [InlineData("AlreadyActive", "already has the production configuration")]
    [InlineData("NotEligible", "Only an active sandbox")]
    [InlineData("QuotaCheckUnavailable", "Try again in a few minutes")]
    [InlineData("SomethingNew", "won't start this")]
    public void A_blocked_allowance_says_why_in_words(string reason, string expected)
    {
        var metrics = BcAdminClient.ParseProductionMatchMetrics(
            $$"""{"requestsPerMonth":3,"requestsRemainingThisMonth":0,"canMatchProductionConfiguration":false,"blockedReason":"{{reason}}"}""");

        metrics.CanMatch.Should().BeFalse();
        metrics.BlockedSentence("CRONUS-Test").Should().Contain(expected);
    }

    /// <summary>The write it guards restarts the customer's environment, so "can't read it" is never "go ahead".</summary>
    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("""{"canMatchProductionConfiguration":false}""")]
    public void An_allowance_that_cannot_be_read_is_not_a_yes(string body)
    {
        var metrics = BcAdminClient.ParseProductionMatchMetrics(body);

        metrics.CanMatch.Should().BeFalse();
        metrics.BlockedSentence("CRONUS-Test").Should().NotBeNull();
        metrics.Hours.Should().Be(72);
    }

    [Fact]
    public void An_unrecognised_refusal_still_names_what_was_being_done()
    {
        var message = BcAdminClient.DescribeSettingsFailure(
            HttpStatusCode.InternalServerError, """{"code":"somethingNew","message":"Boom."}""", "choosing the next update");

        message.Should().Contain("choosing the next update").And.Contain("Boom.");
    }

    [Fact]
    public async Task A_refused_write_throws_with_the_status_attached()
    {
        var (client, _) = Client(HttpStatusCode.BadRequest, """{"code":"environmentNotFound","message":"x"}""");

        var act = () => client.SetAppUpdateCadenceAsync(Token, Family, Environment, BcAppUpdateCadence.Default);

        var thrown = (await act.Should().ThrowAsync<BcApiException>()).Which;
        thrown.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        thrown.Message.Should().Contain("no longer has this environment");
    }

    [Fact]
    public async Task An_empty_cadence_never_reaches_the_api()
    {
        var (client, handler) = Client();

        var act = () => client.SetAppUpdateCadenceAsync(Token, Family, Environment, "  ");

        await act.Should().ThrowAsync<ArgumentException>();
        handler.Method.Should().BeNull();
    }
}
