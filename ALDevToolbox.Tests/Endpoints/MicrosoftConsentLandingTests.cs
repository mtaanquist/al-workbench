using System.Net;
using ALDevToolbox.Endpoints;
using ALDevToolbox.Tests.Infrastructure;
using AwesomeAssertions;

namespace ALDevToolbox.Tests.Endpoints;

/// <summary>
/// When a customer grants admin consent to an app registration whose redirect URI
/// is the Microsoft sign-in callback, Microsoft returns there with no sign-in
/// attached. The callback forwards that to the consent page instead of failing it
/// as a broken sign-in, and the page says what happened without anyone signed in.
/// </summary>
public sealed class MicrosoftConsentLandingTests : IDisposable
{
    private const string Tenant = "11111111-2222-3333-4444-555555555555";

    private readonly TestDb _db = new();
    private readonly EndpointFactory _factory;

    public MicrosoftConsentLandingTests() => _factory = new EndpointFactory(_db);

    public void Dispose()
    {
        _factory.Dispose();
        _db.Dispose();
    }

    [Fact]
    public async Task A_granted_consent_on_the_callback_goes_to_the_consent_page()
    {
        using var client = _factory.CreateClient();

        var response = await client.GetAsync(
            $"{EntraAuthEndpoints.CallbackPath}?admin_consent=True&tenant={Tenant}", TestContext.Current.CancellationToken);

        response.StatusCode.Should().Be(HttpStatusCode.Redirect);
        response.Headers.Location!.ToString()
            .Should().Be($"{RouteConstants.MicrosoftConsent}?admin_consent=True&tenant={Tenant}");
    }

    [Fact]
    public async Task A_refused_consent_on_the_callback_goes_to_the_consent_page_without_microsofts_text()
    {
        using var client = _factory.CreateClient();

        var response = await client.GetAsync(
            $"{EntraAuthEndpoints.CallbackPath}?error=access_denied&error_description=Visit+evil.example&tenant={Tenant}",
            TestContext.Current.CancellationToken);

        response.StatusCode.Should().Be(HttpStatusCode.Redirect);
        var location = response.Headers.Location!.ToString();
        location.Should().Be($"{RouteConstants.MicrosoftConsent}?error=1&tenant={Tenant}");
    }

    [Fact]
    public async Task A_bare_callback_still_fails_as_a_sign_in()
    {
        using var client = _factory.CreateClient();

        var response = await client.GetAsync(EntraAuthEndpoints.CallbackPath, TestContext.Current.CancellationToken);

        response.StatusCode.Should().Be(HttpStatusCode.Redirect);
        response.Headers.Location!.ToString()
            .Should().Be($"{RouteConstants.Login}?{RouteConstants.ErrQuery}=entra-failed");
    }

    [Theory]
    [InlineData($"?admin_consent=True&tenant={Tenant}", "Consent granted", Tenant)]
    [InlineData("?error=1", "Consent wasn't granted", null)]
    [InlineData("", "Nothing to confirm", null)]
    public async Task The_consent_page_shows_the_outcome_to_someone_not_signed_in(string query, string title, string? shows)
    {
        using var client = _factory.CreateClient();

        var response = await client.GetAsync(RouteConstants.MicrosoftConsent + query, TestContext.Current.CancellationToken);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var html = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        WebUtility.HtmlDecode(html).Should().Contain(title);
        if (shows is not null) html.Should().Contain(shows);
    }

    [Fact]
    public async Task The_consent_page_does_not_print_a_tenant_that_is_not_a_guid()
    {
        using var client = _factory.CreateClient();

        var response = await client.GetAsync(
            $"{RouteConstants.MicrosoftConsent}?admin_consent=True&tenant=call-us-on-555", TestContext.Current.CancellationToken);

        var html = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        html.Should().Contain("Consent granted").And.NotContain("call-us-on-555");
    }
}
