using ALDevToolbox.Startup;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;

namespace ALDevToolbox.Tests.Auth;

/// <summary>
/// #1748: on ASP.NET Core 11 the OpenID Connect handler refuses a token without
/// <c>auth_time</c> whenever the request sent <c>max_age</c>, which the Microsoft
/// step-up does. Most Entra app registrations don't emit the claim, so registering
/// authentication must turn that check off and leave the callback's own rule in charge.
/// </summary>
public sealed class EntraMaxAgeSwitchTests
{
    [Fact]
    public void Registering_authentication_turns_off_the_frameworks_max_age_check()
    {
        new ServiceCollection().AddAppAuthentication();

        AppContext.TryGetSwitch(AuthenticationRegistration.DisableOidcMaxAgeValidationSwitch, out var disabled)
            .Should().BeTrue("the switch must be set, not left to its default");
        disabled.Should().BeTrue();
    }
}
