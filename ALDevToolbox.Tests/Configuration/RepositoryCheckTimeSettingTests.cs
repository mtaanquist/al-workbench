using ALDevToolbox.Tests.Infrastructure;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;

namespace ALDevToolbox.Tests.Configuration;

/// <summary>
/// The time of day the nightly repository pass runs, as Administration → Repositories
/// saves it. When the scheduler acts on it is in <c>DependencyDriftSchedulerTests</c>.
/// </summary>
public sealed class RepositoryCheckTimeSettingTests : IDisposable
{
    private readonly TestDb _db = new();

    public void Dispose() => _db.Dispose();

    [Fact]
    public async Task An_organisation_that_never_chose_has_no_time()
    {
        (await _db.NewOrganizationAdminService(_db.NewContext()).GetRepositoryCheckTimeAsync()).Should().BeNull();
    }

    [Fact]
    public async Task A_time_is_stored_to_the_minute_and_can_be_cleared()
    {
        await _db.NewOrganizationAdminService(_db.NewContext()).SetRepositoryCheckTimeAsync(new TimeOnly(20, 30, 45));

        (await _db.NewOrganizationAdminService(_db.NewContext()).GetRepositoryCheckTimeAsync())
            .Should().Be(new TimeOnly(20, 30));
        await using (var read = _db.NewContext())
        {
            (await read.OrganizationSettings.AsNoTracking().SingleAsync(s => s.OrganizationId == TestDb.DefaultOrgId))
                .RepositoryCheckTime.Should().Be(new TimeOnly(20, 30));
        }

        await _db.NewOrganizationAdminService(_db.NewContext()).SetRepositoryCheckTimeAsync(null);
        (await _db.NewOrganizationAdminService(_db.NewContext()).GetRepositoryCheckTimeAsync()).Should().BeNull();
    }
}
