using ALDevToolbox.Domain.Entities;
using ALDevToolbox.Domain.Entities.ObjectExplorer;
using ALDevToolbox.Domain.ValueObjects;
using ALDevToolbox.Services.ObjectExplorer.Bc;
using ALDevToolbox.Tests.Infrastructure;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;

namespace ALDevToolbox.Tests.ObjectExplorer;

/// <summary>
/// Planned upgrades (issue #984): the header, its lines, and the rules around them - the
/// grant on every line, one open upgrade per environment, nothing removed once something has
/// been sent, and lines from a solution the caller cannot see left out rather than shown.
/// Built on <see cref="UpgradeActionTestFixture"/>, whose acting user holds the
/// environment-updates grant on every customer it seeds.
/// </summary>
public sealed class EnvironmentUpgradeServiceTests : IDisposable
{
    private readonly UpgradeActionTestFixture _f = new();

    public void Dispose() => _f.Dispose();

    // ── Creating and editing the header ─────────────────────────────────

    [Fact]
    public async Task Create_stores_the_details_trimmed_and_names_the_creator()
    {
        var id = await CreateAsync("  28.5 in November 2026  ", " 28.05 ", note: "  Ring before 20:00  ");

        await using var ctx = _f.Db.NewContext();
        var stored = await ctx.OeEnvironmentUpgrades.AsNoTracking().SingleAsync(u => u.Id == id);
        stored.Name.Should().Be("28.5 in November 2026");
        stored.TargetVersion.Should().Be("28.5", "one spelling of a release, whatever was typed");
        stored.Note.Should().Be("Ring before 20:00");
        stored.CreatedBy.Should().Contain("Anna Jensen");
        stored.CreatedByUserId.Should().Be(UpgradeActionTestFixture.FlagUserId);
        stored.ClosedAt.Should().BeNull();
    }

    [Theory]
    [InlineData("", "28.5", "Name")]
    [InlineData("   ", "28.5", "Name")]
    [InlineData("Wave", "", "TargetVersion")]
    [InlineData("Wave", "28", "TargetVersion")]
    [InlineData("Wave", "28.5.1", "TargetVersion")]
    [InlineData("Wave", "next", "TargetVersion")]
    public async Task Create_refuses_a_missing_name_or_a_version_that_is_not_major_minor(
        string name, string version, string field)
    {
        var act = () => CreateAsync(name, version);

        (await act.Should().ThrowAsync<PlanValidationException>()).Which.Errors.Should().ContainKey(field);
    }

    [Fact]
    public async Task Create_refuses_a_name_over_the_column_length()
    {
        var act = () => CreateAsync(new string('x', EnvironmentUpgradeService.NameMaxLength + 1), "28.5");

        (await act.Should().ThrowAsync<PlanValidationException>()).Which.Errors.Should().ContainKey("Name");
    }

    [Fact]
    public async Task Create_refuses_an_overlong_note()
    {
        var act = () => CreateAsync("Wave", "28.5", note: new string('x', EnvironmentUpgradeService.NoteMaxLength + 1));

        (await act.Should().ThrowAsync<PlanValidationException>()).Which.Errors.Should().ContainKey("Note");
    }

    [Fact]
    public async Task Details_can_be_changed_while_open_but_not_once_done()
    {
        var id = await CreateAsync();
        await using (var ctx = _f.Db.NewContext())
        {
            await _f.Upgrades(ctx).UpdateDetailsAsync(id, "28.5 in December", "28.5", null, null);
        }
        await using (var ctx = _f.Db.NewContext())
        {
            (await ctx.OeEnvironmentUpgrades.AsNoTracking().SingleAsync(u => u.Id == id)).Name
                .Should().Be("28.5 in December");
        }

        await CloseAsync(id);

        await using (var ctx = _f.Db.NewContext())
        {
            var act = () => _f.Upgrades(ctx).UpdateDetailsAsync(id, "Renamed", "28.5", null, null);
            (await act.Should().ThrowAsync<PlanValidationException>()).Which.Errors.Should().ContainKey("Upgrade");
        }
    }

    [Fact]
    public async Task The_date_move_after_an_update_is_on_by_default_and_can_be_turned_off()
    {
        var id = await CreateAsync();
        await using (var ctx = _f.Db.NewContext())
        {
            (await ctx.OeEnvironmentUpgrades.AsNoTracking().SingleAsync(u => u.Id == id)).MoveDateAfterUpdate
                .Should().BeTrue();
            await _f.Upgrades(ctx).UpdateDetailsAsync(id, "28.5 in December", "28.5", null, null, moveDateAfterUpdate: false);
        }
        await using (var ctx = _f.Db.NewContext())
        {
            (await _f.Upgrades(ctx).GetAsync(id))!.Upgrade.MoveDateAfterUpdate.Should().BeFalse();
            // A caller that doesn't show the option leaves it alone.
            await _f.Upgrades(ctx).UpdateDetailsAsync(id, "28.5 in January", "28.5", null, null);
        }
        await using (var ctx = _f.Db.NewContext())
        {
            (await _f.Upgrades(ctx).GetAsync(id))!.Upgrade.MoveDateAfterUpdate.Should().BeFalse();
        }
    }

    // ── Adding lines ────────────────────────────────────────────────────

    [Fact]
    public async Task Adding_puts_the_environment_on_and_a_repeat_is_passed_over()
    {
        var (_, envId) = await _f.SeedCustomerAsync();
        var id = await CreateAsync();

        var first = await AddAsync(id, envId);
        var again = await AddAsync(id, envId);

        first.Added.Should().Equal(envId);
        again.Added.Should().BeEmpty();
        again.AlreadyOnIt.Should().Equal(envId);
        again.Refused.Should().BeEmpty();

        await using var ctx = _f.Db.NewContext();
        var line = await ctx.OeEnvironmentUpgradeLines.AsNoTracking().SingleAsync();
        line.IsOpen.Should().BeTrue();
        line.UpgradeId.Should().Be(id);
    }

    [Fact]
    public async Task The_summary_counts_how_many_of_its_environments_are_Production()
    {
        var (projectId, prodId) = await _f.SeedCustomerAsync();
        int sandboxId;
        await using (var ctx = _f.Db.NewContext())
        {
            var sandbox = new OeProjectEnvironment
            {
                OrganizationId = TestDb.DefaultOrgId, ProjectId = projectId, Name = "Sandbox",
                Type = "Sandbox", ApplicationFamily = "BusinessCentral", Status = "Active",
                Version = "27.5.12345.0", FetchedAt = DateTime.UtcNow,
            };
            ctx.OeProjectEnvironments.Add(sandbox);
            await ctx.SaveChangesAsync();
            sandboxId = sandbox.Id;
        }
        var id = await CreateAsync();
        await AddAsync(id, prodId);
        await AddAsync(id, sandboxId);

        await using var read = _f.Db.NewContext();
        var summary = (await _f.Upgrades(read).ListOpenAsync()).Single();
        summary.LineCount.Should().Be(2);
        summary.ProductionCount.Should().Be(1);
    }

    [Fact]
    public async Task Adding_is_refused_per_environment_without_the_grant()
    {
        var (_, allowed) = await _f.SeedCustomerAsync();
        var (_, notAllowed) = await SeedCustomerWithoutUpdateTeamAsync(ProjectVisibility.Public);
        var id = await CreateAsync();

        var result = await AddAsync(id, allowed, notAllowed);

        result.Added.Should().Equal(allowed);
        result.Refused.Should().ContainKey(notAllowed.ToString())
            .WhoseValue.Should().Contain("can't schedule upgrades");
    }

    [Fact]
    public async Task An_environment_on_another_open_upgrade_is_refused_naming_it()
    {
        var (_, envId) = await _f.SeedCustomerAsync();
        var first = await CreateAsync("28.5 in November 2026");
        var second = await CreateAsync("28.5 stragglers");
        await AddAsync(first, envId);

        var result = await AddAsync(second, envId);

        result.Added.Should().BeEmpty();
        result.Refused[envId.ToString()].Should().Contain("\"28.5 in November 2026\"");
    }

    [Fact]
    public async Task An_environment_deleted_in_Business_Central_is_refused()
    {
        var (_, envId) = await _f.SeedCustomerAsync();
        await using (var ctx = _f.Db.NewContext())
        {
            var env = await ctx.OeProjectEnvironments.SingleAsync(e => e.Id == envId);
            env.SoftDeletedOn = DateTime.UtcNow;
            await ctx.SaveChangesAsync();
        }
        var id = await CreateAsync();

        var result = await AddAsync(id, envId);

        result.Refused[envId.ToString()].Should().Contain("deleted in Business Central");
    }

    [Fact]
    public async Task An_environment_from_a_solution_the_caller_cannot_see_is_refused_as_if_it_did_not_exist()
    {
        var (_, hidden) = await SeedCustomerWithoutUpdateTeamAsync(ProjectVisibility.Private);
        var id = await CreateAsync();

        var result = await AddAsync(id, hidden);

        result.Refused[hidden.ToString()].Should().Contain("no longer exists");
    }

    [Fact]
    public async Task Nothing_can_be_added_to_a_done_upgrade()
    {
        var (_, envId) = await _f.SeedCustomerAsync();
        var id = await CreateAsync();
        await CloseAsync(id);

        var act = () => AddAsync(id, envId);

        (await act.Should().ThrowAsync<PlanValidationException>()).Which.Errors.Should().ContainKey("Upgrade");
    }

    [Fact]
    public async Task The_database_holds_one_open_upgrade_per_environment_even_past_the_service()
    {
        var (projectId, envId) = await _f.SeedCustomerAsync();
        var first = await CreateAsync("One");
        var second = await CreateAsync("Two");
        await AddAsync(first, envId);

        await using var ctx = _f.Db.NewContext();
        ctx.OeEnvironmentUpgradeLines.Add(new OeEnvironmentUpgradeLine
        {
            OrganizationId = TestDb.DefaultOrgId, UpgradeId = second, EnvironmentId = envId,
            ProjectId = projectId, IsOpen = true, AddedAt = DateTime.UtcNow,
        });
        var act = () => ctx.SaveChangesAsync();

        await act.Should().ThrowAsync<DbUpdateException>("the filtered unique index is what holds when two requests race");
    }

    // ── Removing lines ──────────────────────────────────────────────────

    [Fact]
    public async Task A_line_can_be_removed_while_nothing_has_been_sent()
    {
        var (_, envId) = await _f.SeedCustomerAsync();
        var id = await CreateAsync();
        await AddAsync(id, envId);
        var lineId = await LineIdAsync(id, envId);

        await using (var ctx = _f.Db.NewContext())
        {
            await _f.Upgrades(ctx).RemoveLineAsync(lineId);
        }

        await using var verify = _f.Db.NewContext();
        (await verify.OeEnvironmentUpgradeLines.AnyAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task A_line_stays_once_an_action_has_been_taken_from_the_upgrade()
    {
        var (projectId, envId) = await _f.SeedCustomerAsync();
        var id = await CreateAsync();
        await AddAsync(id, envId);
        var lineId = await LineIdAsync(id, envId);
        await BookFromUpgradeAsync(projectId, envId, id);

        await using var ctx = _f.Db.NewContext();
        var act = () => _f.Upgrades(ctx).RemoveLineAsync(lineId);

        (await act.Should().ThrowAsync<PlanValidationException>()).Which.Errors.Should().ContainKey("Line");
    }

    // ── Checking and assigning ──────────────────────────────────────────

    [Fact]
    public async Task Checking_stamps_the_person_and_time_and_unchecking_clears_them()
    {
        var (_, envId) = await _f.SeedCustomerAsync();
        var id = await CreateAsync();
        await AddAsync(id, envId);
        var lineId = await LineIdAsync(id, envId);

        await using (var ctx = _f.Db.NewContext())
        {
            await _f.Upgrades(ctx).SetCheckedAsync(lineId, true, "  posting OK, reports OK  ");
        }
        await using (var ctx = _f.Db.NewContext())
        {
            var line = await ctx.OeEnvironmentUpgradeLines.AsNoTracking().SingleAsync();
            line.CheckedAt.Should().Be(_f.Clock.GetUtcNow().UtcDateTime);
            line.CheckedByUserId.Should().Be(UpgradeActionTestFixture.FlagUserId);
            line.CheckedBy.Should().Contain("Anna Jensen");
            line.Note.Should().Be("posting OK, reports OK");
        }

        await using (var ctx = _f.Db.NewContext())
        {
            await _f.Upgrades(ctx).SetCheckedAsync(lineId, false, "posting OK, reports OK");
        }
        await using (var ctx = _f.Db.NewContext())
        {
            var line = await ctx.OeEnvironmentUpgradeLines.AsNoTracking().SingleAsync();
            line.CheckedAt.Should().BeNull();
            line.CheckedByUserId.Should().BeNull();
            line.CheckedBy.Should().BeNull();
            line.Note.Should().Be("posting OK, reports OK", "the note is the person's, not the tick's");
        }
    }

    [Fact]
    public async Task Changing_the_note_on_a_checked_line_keeps_the_stamp_of_whoever_checked_it()
    {
        var (_, envId) = await _f.SeedCustomerAsync();
        var id = await CreateAsync();
        await AddAsync(id, envId);
        var lineId = await LineIdAsync(id, envId);
        await using (var ctx = _f.Db.NewContext())
        {
            await _f.Upgrades(ctx).SetCheckedAsync(lineId, true, null);
        }
        var checkedAt = _f.Clock.GetUtcNow().UtcDateTime;

        // Later, somebody else on the update team adds what was looked at.
        await using (var ctx = _f.Db.NewContext())
        {
            (await ctx.TeamMembers.SingleAsync(m => m.UserId == UpgradeActionTestFixture.PlainTeamUserId)).ManagesUpdates = true;
            await ctx.SaveChangesAsync();
        }
        _f.Clock.Advance(TimeSpan.FromHours(2));
        _f.ActAs(UpgradeActionTestFixture.PlainTeamUserId);
        await using (var ctx = _f.Db.NewContext())
        {
            await _f.Upgrades(ctx).SetCheckedAsync(lineId, true, "reports OK");
        }

        await using var read = _f.Db.NewContext();
        var line = await read.OeEnvironmentUpgradeLines.AsNoTracking().SingleAsync();
        line.Note.Should().Be("reports OK");
        line.CheckedAt.Should().Be(checkedAt);
        line.CheckedByUserId.Should().Be(UpgradeActionTestFixture.FlagUserId);
        line.CheckedBy.Should().Contain("Anna Jensen");
    }

    [Fact]
    public async Task A_note_on_its_own_leaves_the_tick_as_it_is_stored()
    {
        var (_, envId) = await _f.SeedCustomerAsync();
        var id = await CreateAsync();
        await AddAsync(id, envId);
        var lineId = await LineIdAsync(id, envId);

        // Nobody has ticked it: a note does not tick it.
        await using (var ctx = _f.Db.NewContext())
        {
            await _f.Upgrades(ctx).SetLineNoteAsync(lineId, "  waiting for the customer  ");
        }
        await using (var ctx = _f.Db.NewContext())
        {
            var line = await ctx.OeEnvironmentUpgradeLines.AsNoTracking().SingleAsync();
            line.CheckedAt.Should().BeNull("saving a note must not tick a line");
            line.Note.Should().Be("waiting for the customer");
        }

        // Ticked by the flag holder; a colleague's note keeps that stamp.
        await using (var ctx = _f.Db.NewContext())
        {
            await _f.Upgrades(ctx).SetCheckedAsync(lineId, true);
        }
        var checkedAt = _f.Clock.GetUtcNow().UtcDateTime;
        await using (var ctx = _f.Db.NewContext())
        {
            (await ctx.TeamMembers.SingleAsync(m => m.UserId == UpgradeActionTestFixture.PlainTeamUserId)).ManagesUpdates = true;
            await ctx.SaveChangesAsync();
        }
        _f.Clock.Advance(TimeSpan.FromHours(1));
        _f.ActAs(UpgradeActionTestFixture.PlainTeamUserId);
        await using (var ctx = _f.Db.NewContext())
        {
            await _f.Upgrades(ctx).SetLineNoteAsync(lineId, "reports OK");
        }

        await using var read = _f.Db.NewContext();
        var after = await read.OeEnvironmentUpgradeLines.AsNoTracking().SingleAsync();
        after.Note.Should().Be("reports OK");
        after.CheckedAt.Should().Be(checkedAt);
        after.CheckedByUserId.Should().Be(UpgradeActionTestFixture.FlagUserId);
    }

    [Fact]
    public async Task A_tick_on_its_own_keeps_the_stored_note()
    {
        var (_, envId) = await _f.SeedCustomerAsync();
        var id = await CreateAsync();
        await AddAsync(id, envId);
        var lineId = await LineIdAsync(id, envId);
        await using (var ctx = _f.Db.NewContext())
        {
            await _f.Upgrades(ctx).SetLineNoteAsync(lineId, "posting OK");
        }

        await using (var ctx = _f.Db.NewContext())
        {
            await _f.Upgrades(ctx).SetCheckedAsync(lineId, true);
        }
        await using (var ctx = _f.Db.NewContext())
        {
            var line = await ctx.OeEnvironmentUpgradeLines.AsNoTracking().SingleAsync();
            line.CheckedAt.Should().NotBeNull();
            line.Note.Should().Be("posting OK");
        }

        await using (var ctx = _f.Db.NewContext())
        {
            await _f.Upgrades(ctx).SetCheckedAsync(lineId, false);
        }
        await using var read = _f.Db.NewContext();
        var after = await read.OeEnvironmentUpgradeLines.AsNoTracking().SingleAsync();
        after.CheckedAt.Should().BeNull();
        after.Note.Should().Be("posting OK");
    }

    [Fact]
    public async Task A_note_on_its_own_over_500_characters_is_refused()
    {
        var (_, envId) = await _f.SeedCustomerAsync();
        var id = await CreateAsync();
        await AddAsync(id, envId);
        var lineId = await LineIdAsync(id, envId);
        await using var ctx = _f.Db.NewContext();

        var act = () => _f.Upgrades(ctx).SetLineNoteAsync(lineId, new string('x', 501));

        (await act.Should().ThrowAsync<PlanValidationException>()).Which.Errors.Should().ContainKey("Note");
    }

    [Fact]
    public async Task A_check_note_over_500_characters_is_refused()
    {
        var (_, envId) = await _f.SeedCustomerAsync();
        var id = await CreateAsync();
        await AddAsync(id, envId);
        var lineId = await LineIdAsync(id, envId);

        await using var ctx = _f.Db.NewContext();
        var act = () => _f.Upgrades(ctx).SetCheckedAsync(lineId, true, new string('x', 501));

        (await act.Should().ThrowAsync<PlanValidationException>()).Which.Errors.Should().ContainKey("Note");
    }

    [Fact]
    public async Task Checking_needs_the_grant()
    {
        var (_, envId) = await _f.SeedCustomerAsync();
        var id = await CreateAsync();
        await AddAsync(id, envId);
        var lineId = await LineIdAsync(id, envId);

        // On the team, so can see the solution, but without the updates flag.
        _f.ActAs(UpgradeActionTestFixture.PlainTeamUserId);
        await using var ctx = _f.Db.NewContext();
        var act = () => _f.Upgrades(ctx).SetCheckedAsync(lineId, true, null);

        await act.Should().ThrowAsync<ProjectAccessDeniedException>();
    }

    [Fact]
    public async Task A_line_can_be_assigned_and_the_upgrade_names_the_assignee()
    {
        var (_, envId) = await _f.SeedCustomerAsync();
        var id = await CreateAsync();
        await AddAsync(id, envId);
        var lineId = await LineIdAsync(id, envId);

        await using (var ctx = _f.Db.NewContext())
        {
            await _f.Upgrades(ctx).AssignAsync(lineId, UpgradeActionTestFixture.PlainTeamUserId);
        }

        await using (var ctx = _f.Db.NewContext())
        {
            var detail = await _f.Upgrades(ctx).GetAsync(id);
            detail!.Lines.Single().AssigneeUserId.Should().Be(UpgradeActionTestFixture.PlainTeamUserId);
            detail.Lines.Single().AssigneeName.Should().Be("colleague@example.com");
        }

        // A real person, in another organisation: the refusal must be about the organisation,
        // not merely about an id nobody has (#1276).
        var stranger = await SeedOtherOrganisationUserAsync();
        await using (var ctx = _f.Db.NewContext())
        {
            var act = () => _f.Upgrades(ctx).AssignAsync(lineId, stranger);
            (await act.Should().ThrowAsync<PlanValidationException>()).Which.Errors.Should().ContainKey("Assignee");
        }

        await using (var verify = _f.Db.NewContext())
        {
            (await verify.OeEnvironmentUpgradeLines.AsNoTracking().SingleAsync(l => l.Id == lineId))
                .AssigneeUserId.Should().Be(UpgradeActionTestFixture.PlainTeamUserId);
        }
    }

    // ── Done and reopen ─────────────────────────────────────────────────

    [Fact]
    public async Task Marking_done_returns_the_unchecked_count_and_frees_the_environments()
    {
        var (projectId, a) = await _f.SeedCustomerAsync();
        var b = await SeedEnvironmentAsync(projectId, "UAT");
        var id = await CreateAsync();
        await AddAsync(id, a, b);
        await using (var ctx = _f.Db.NewContext())
        {
            await _f.Upgrades(ctx).SetCheckedAsync(await LineIdAsync(id, a), true, null);
        }

        int unchecked_;
        await using (var ctx = _f.Db.NewContext())
        {
            unchecked_ = await _f.Upgrades(ctx).CloseAsync(id);
        }

        unchecked_.Should().Be(1);
        await using (var ctx = _f.Db.NewContext())
        {
            var upgrade = await ctx.OeEnvironmentUpgrades.AsNoTracking().Include(u => u.Lines).SingleAsync();
            upgrade.ClosedAt.Should().Be(_f.Clock.GetUtcNow().UtcDateTime);
            upgrade.ClosedBy.Should().Contain("Anna Jensen");
            upgrade.Lines.Should().OnlyContain(l => !l.IsOpen);
        }

        // Freed: the same environment can now go on a new open upgrade.
        var next = await CreateAsync("Next wave");
        (await AddAsync(next, a)).Added.Should().Equal(a);
    }

    [Fact]
    public async Task Reopen_puts_it_back_and_holds_its_environments_again()
    {
        var (_, envId) = await _f.SeedCustomerAsync();
        var id = await CreateAsync();
        await AddAsync(id, envId);
        await CloseAsync(id);

        await using (var ctx = _f.Db.NewContext())
        {
            await _f.Upgrades(ctx).ReopenAsync(id);
        }

        await using var verify = _f.Db.NewContext();
        var upgrade = await verify.OeEnvironmentUpgrades.AsNoTracking().Include(u => u.Lines).SingleAsync();
        upgrade.ClosedAt.Should().BeNull();
        upgrade.ClosedBy.Should().BeNull();
        upgrade.Lines.Should().OnlyContain(l => l.IsOpen);
    }

    [Fact]
    public async Task A_page_that_marked_an_upgrade_done_sees_someone_else_reopen_it()
    {
        var (projectId, a) = await _f.SeedCustomerAsync();
        var b = await SeedEnvironmentAsync(projectId, "UAT");
        var id = await CreateAsync();
        await AddAsync(id, a);

        // Ann's page keeps one context for the whole visit (#1236).
        await using var ann = _f.Db.NewContext();
        await _f.Upgrades(ann).CloseAsync(id);

        await using (var bob = _f.Db.NewContext())
        {
            await _f.Upgrades(bob).ReopenAsync(id);
        }

        // Ann's next write reads it open, as it is.
        (await _f.Upgrades(ann).AddLinesAsync(id, [b])).Added.Should().Equal(b);
    }

    [Fact]
    public async Task A_page_that_reopened_an_upgrade_sees_someone_else_mark_it_done()
    {
        var (projectId, a) = await _f.SeedCustomerAsync();
        var b = await SeedEnvironmentAsync(projectId, "UAT");
        var id = await CreateAsync();
        await AddAsync(id, a);
        await CloseAsync(id);

        await using var ann = _f.Db.NewContext();
        await _f.Upgrades(ann).ReopenAsync(id);

        await CloseAsync(id);

        // Ann's page still has it open; the write must not put open lines on a done upgrade.
        var add = () => _f.Upgrades(ann).AddLinesAsync(id, [b]);
        await add.Should().ThrowAsync<PlanValidationException>();
        await using var verify = _f.Db.NewContext();
        (await verify.OeEnvironmentUpgradeLines.AsNoTracking().AnyAsync(l => l.EnvironmentId == b)).Should().BeFalse();
    }

    [Fact]
    public async Task Reopen_is_refused_when_an_environment_has_moved_to_another_open_upgrade()
    {
        var (_, envId) = await _f.SeedCustomerAsync();
        var id = await CreateAsync("28.5 in November 2026");
        await AddAsync(id, envId);
        await CloseAsync(id);
        var other = await CreateAsync("28.5 stragglers");
        await AddAsync(other, envId);

        await using var ctx = _f.Db.NewContext();
        var act = () => _f.Upgrades(ctx).ReopenAsync(id);

        (await act.Should().ThrowAsync<PlanValidationException>()).Which.Errors["Upgrade"]
            .Should().Contain("Production").And.Contain("\"28.5 stragglers\"");
    }

    // ── Leftovers ───────────────────────────────────────────────────────

    [Fact]
    public async Task Leftovers_carry_the_failed_and_the_never_started_into_a_new_upgrade()
    {
        var (projectId, updated) = await _f.SeedCustomerAsync();
        var failed = await SeedEnvironmentAsync(projectId, "UAT");
        var planned = await SeedEnvironmentAsync(projectId, "Training");
        var checkedEnv = await SeedEnvironmentAsync(projectId, "Test");
        var id = await CreateAsync("28.5 in November 2026", "28.5", note: "Ring first");
        await AddAsync(id, updated, failed, planned, checkedEnv);
        await using (var ctx = _f.Db.NewContext())
        {
            await _f.Upgrades(ctx).UpdateDetailsAsync(id, "28.5 in November 2026", "28.5", null, "Ring first",
                moveDateAfterUpdate: false);
        }

        await SetVersionAsync(updated, "28.5.40000.0");
        await AddActionAsync(id, projectId, failed, UpgradeActionKind.RunNow, UpgradeActionStatus.Failed);
        await using (var ctx = _f.Db.NewContext())
        {
            await _f.Upgrades(ctx).SetCheckedAsync(await LineIdAsync(id, checkedEnv), true, null);
        }
        await CloseAsync(id);

        int next;
        await using (var ctx = _f.Db.NewContext())
        {
            next = await _f.Upgrades(ctx).CreateFromLeftoversAsync(id, "28.5 second pass");
        }

        await using var verify = _f.Db.NewContext();
        var created = await verify.OeEnvironmentUpgrades.AsNoTracking().Include(u => u.Lines).SingleAsync(u => u.Id == next);
        created.TargetVersion.Should().Be("28.5");
        created.Note.Should().Be("Ring first");
        created.MoveDateAfterUpdate.Should().BeFalse("the second pass is the same wave, so it keeps the team's choice");
        created.ClosedAt.Should().BeNull();
        created.Lines.Select(l => l.EnvironmentId).Should().BeEquivalentTo([failed, planned]);
        created.Lines.Should().OnlyContain(l => l.IsOpen);
    }

    [Fact]
    public async Task Leftovers_need_the_source_marked_done_first()
    {
        var (_, envId) = await _f.SeedCustomerAsync();
        var id = await CreateAsync();
        await AddAsync(id, envId);

        await using var ctx = _f.Db.NewContext();
        var act = () => _f.Upgrades(ctx).CreateFromLeftoversAsync(id, "Second pass");

        (await act.Should().ThrowAsync<PlanValidationException>()).Which.Errors["Upgrade"].Should().Contain("done first");
    }

    [Fact]
    public async Task Leftovers_are_refused_when_there_are_none()
    {
        var (_, envId) = await _f.SeedCustomerAsync();
        var id = await CreateAsync();
        await AddAsync(id, envId);
        await SetVersionAsync(envId, "28.5.1.0");
        await CloseAsync(id);

        await using var ctx = _f.Db.NewContext();
        var act = () => _f.Upgrades(ctx).CreateFromLeftoversAsync(id, "Second pass");

        (await act.Should().ThrowAsync<PlanValidationException>()).Which.Errors.Should().ContainKey("Upgrade");
    }

    // ── Delete ──────────────────────────────────────────────────────────

    [Fact]
    public async Task An_upgrade_nothing_was_done_from_can_be_deleted_with_its_lines()
    {
        var (_, envId) = await _f.SeedCustomerAsync();
        var id = await CreateAsync();
        await AddAsync(id, envId);

        await using (var ctx = _f.Db.NewContext())
        {
            await _f.Upgrades(ctx).DeleteAsync(id);
        }

        await using var verify = _f.Db.NewContext();
        (await verify.OeEnvironmentUpgrades.AnyAsync()).Should().BeFalse();
        (await verify.OeEnvironmentUpgradeLines.AnyAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task An_upgrade_something_was_sent_from_cannot_be_deleted()
    {
        var (projectId, envId) = await _f.SeedCustomerAsync();
        var id = await CreateAsync();
        await AddAsync(id, envId);
        await BookFromUpgradeAsync(projectId, envId, id);

        await using var ctx = _f.Db.NewContext();
        var act = () => _f.Upgrades(ctx).DeleteAsync(id);

        (await act.Should().ThrowAsync<PlanValidationException>()).Which.Errors["Upgrade"].Should().Contain("Mark it done");
    }

    // ── Reading, and the visibility join ────────────────────────────────

    [Fact]
    public async Task The_upgrade_shows_each_line_with_its_state_and_its_last_action()
    {
        var (projectId, envId) = await _f.SeedCustomerAsync();
        var id = await CreateAsync("28.5 in November 2026");
        await AddAsync(id, envId);
        await BookFromUpgradeAsync(projectId, envId, id);

        await using var ctx = _f.Db.NewContext();
        var detail = await _f.Upgrades(ctx).GetAsync(id);

        detail.Should().NotBeNull();
        var line = detail!.Lines.Single();
        line.Environment.EnvironmentId.Should().Be(envId);
        line.State.Should().Be(UpgradeLineState.Booked);
        line.LastAction!.UpgradeName.Should().Be("28.5 in November 2026");
        detail.Upgrade.Status.Should().Be(UpgradeStatus.InProgress);
    }

    [Fact]
    public async Task A_line_from_a_solution_the_caller_cannot_see_is_left_out_of_the_upgrade_and_its_counts()
    {
        var (_, visibleEnv) = await _f.SeedCustomerAsync();
        var (hiddenProject, hiddenEnv) = await SeedCustomerWithoutUpdateTeamAsync(ProjectVisibility.Private);
        var id = await CreateAsync();
        await AddAsync(id, visibleEnv);

        // Put there by somebody who could see it; this caller cannot.
        await using (var ctx = _f.Db.NewContext())
        {
            ctx.OeEnvironmentUpgradeLines.Add(new OeEnvironmentUpgradeLine
            {
                OrganizationId = TestDb.DefaultOrgId, UpgradeId = id, EnvironmentId = hiddenEnv,
                ProjectId = hiddenProject, IsOpen = true, AddedAt = DateTime.UtcNow,
            });
            await ctx.SaveChangesAsync();
        }

        await using (var ctx = _f.Db.NewContext())
        {
            var detail = await _f.Upgrades(ctx).GetAsync(id);
            detail!.Lines.Select(l => l.Environment.EnvironmentId).Should().Equal(visibleEnv);
            detail.Upgrade.LineCount.Should().Be(1);

            var open = await _f.Upgrades(ctx).ListOpenAsync();
            open.Single().LineCount.Should().Be(1);
            open.Single().Count(UpgradeLineState.Planned).Should().Be(1);
        }
    }

    [Fact]
    public async Task The_open_list_counts_lines_by_state_and_the_archive_is_searchable()
    {
        var (projectId, a) = await _f.SeedCustomerAsync();
        var b = await SeedEnvironmentAsync(projectId, "UAT");
        var open = await CreateAsync("29.1 in January 2027", "29.1");
        await AddAsync(open, a, b);
        await SetVersionAsync(a, "29.1.1.0");
        var done = await CreateAsync("28.5 in November 2026", "28.5");
        await CloseAsync(done);

        await using var ctx = _f.Db.NewContext();
        var svc = _f.Upgrades(ctx);

        var list = await svc.ListOpenAsync();
        list.Select(u => u.Id).Should().Equal(open);
        list.Single().Count(UpgradeLineState.Updated).Should().Be(1);
        list.Single().Count(UpgradeLineState.Planned).Should().Be(1);
        list.Single().Status.Should().Be(UpgradeStatus.InProgress);

        (await svc.ListArchivedAsync()).Select(u => u.Id).Should().Equal(done);
        (await svc.ListArchivedAsync("november")).Select(u => u.Id).Should().Equal(done);
        (await svc.ListArchivedAsync("28.5")).Select(u => u.Id).Should().Equal(done);
        (await svc.ListArchivedAsync("29.1")).Should().BeEmpty();
    }

    // ── The picker's lock ───────────────────────────────────────────────

    [Fact]
    public async Task Open_line_owners_name_the_open_upgrade_and_forget_a_done_one()
    {
        var (projectId, onOpen) = await _f.SeedCustomerAsync();
        var onDone = await SeedEnvironmentAsync(projectId, "UAT");
        await SeedEnvironmentAsync(projectId, "Training");
        var open = await CreateAsync("29.1 in January 2027", "29.1");
        var done = await CreateAsync("28.5 in November 2026", "28.5");
        await AddAsync(open, onOpen);
        await AddAsync(done, onDone);
        await CloseAsync(done);

        await using var ctx = _f.Db.NewContext();
        var owners = await _f.Upgrades(ctx).ListOpenLineOwnersAsync();

        owners.Keys.Should().BeEquivalentTo([onOpen], "a done upgrade frees its environments, and one on none is free");
        owners[onOpen].Should().Be(new UpgradeLineOwner(open, "29.1 in January 2027"));
    }

    [Fact]
    public async Task Open_line_owners_leave_out_a_line_from_a_solution_the_caller_cannot_see()
    {
        var (_, visibleEnv) = await _f.SeedCustomerAsync();
        var (hiddenProject, hiddenEnv) = await SeedCustomerWithoutUpdateTeamAsync(ProjectVisibility.Private);
        var id = await CreateAsync();
        await AddAsync(id, visibleEnv);

        // Put there by somebody who could see it; this caller cannot.
        await using (var ctx = _f.Db.NewContext())
        {
            ctx.OeEnvironmentUpgradeLines.Add(new OeEnvironmentUpgradeLine
            {
                OrganizationId = TestDb.DefaultOrgId, UpgradeId = id, EnvironmentId = hiddenEnv,
                ProjectId = hiddenProject, IsOpen = true, AddedAt = DateTime.UtcNow,
            });
            await ctx.SaveChangesAsync();
        }

        await using (var ctx = _f.Db.NewContext())
        {
            var owners = await _f.Upgrades(ctx).ListOpenLineOwnersAsync();
            owners.Keys.Should().BeEquivalentTo([visibleEnv]);
        }
    }

    // ── Actions carry the upgrade ───────────────────────────────────────

    [Fact]
    public async Task An_action_run_from_an_upgrade_carries_its_id_into_the_history()
    {
        var (projectId, envId) = await _f.SeedCustomerAsync();
        var id = await CreateAsync("28.5 in November 2026");
        await AddAsync(id, envId);
        var actionId = await BookFromUpgradeAsync(projectId, envId, id);

        (await _f.ReadActionAsync(actionId)).UpgradeId.Should().Be(id);

        await using var ctx = _f.Db.NewContext();
        var feed = await _f.Svc(ctx).ListEnvironmentActivityAsync(projectId, envId);
        feed.Single().UpgradeId.Should().Be(id);
        feed.Single().UpgradeName.Should().Be("28.5 in November 2026");
    }

    [Fact]
    public async Task An_ad_hoc_action_carries_no_upgrade()
    {
        var (projectId, envId) = await _f.SeedCustomerAsync();

        await using var ctx = _f.Db.NewContext();
        var row = await _f.Svc(ctx).ScheduleUpgradeActionAsync(
            projectId, envId, UpgradeActionKind.RunNow, _f.Clock.GetUtcNow().AddHours(4));

        row.UpgradeId.Should().BeNull();
        (await _f.ReadActionAsync(row.Id)).UpgradeId.Should().BeNull();
    }

    [Fact]
    public async Task An_action_cannot_claim_an_upgrade_its_environment_is_not_on()
    {
        var (projectId, envId) = await _f.SeedCustomerAsync();
        var id = await CreateAsync();

        await using var ctx = _f.Db.NewContext();
        var act = () => _f.Svc(ctx).ScheduleUpgradeActionAsync(
            projectId, envId, UpgradeActionKind.RunNow, _f.Clock.GetUtcNow().AddHours(4), upgradeId: id);

        (await act.Should().ThrowAsync<PlanValidationException>()).Which.Errors.Should().ContainKey("Upgrade");
    }

    /// <summary>
    /// A closed upgrade is the record of a finished wave: its environment is still on it,
    /// but a new action credited to it would rewrite that record.
    /// </summary>
    [Fact]
    public async Task An_action_cannot_claim_an_upgrade_that_has_been_marked_done()
    {
        var (projectId, envId) = await _f.SeedCustomerAsync();
        var id = await CreateAsync();
        await AddAsync(id, envId);
        await CloseAsync(id);

        await using (var ctx = _f.Db.NewContext())
        {
            var act = () => _f.Svc(ctx).ScheduleUpgradeActionAsync(
                projectId, envId, UpgradeActionKind.RunNow, _f.Clock.GetUtcNow().AddHours(4), upgradeId: id);
            (await act.Should().ThrowAsync<PlanValidationException>()).Which.Errors["Upgrade"].Should().Be(
                "This environment isn't on that upgrade any more, or the upgrade has been marked done. Reload the upgrade and try again.");
        }

        await using var verify = _f.Db.NewContext();
        (await verify.OeEnvironmentUpgradeLines.AnyAsync(l => l.UpgradeId == id && l.EnvironmentId == envId))
            .Should().BeTrue("the environment is still on the upgrade; only its being done refuses the booking");
        (await verify.OeEnvironmentUpgradeActions.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task A_booked_action_keeps_its_upgrade_when_the_worker_fires_it()
    {
        var (projectId, envId) = await _f.SeedCustomerAsync();
        var id = await CreateAsync();
        await AddAsync(id, envId);
        _f.Admin.OnUpdates = () => OnOffer(selected: "28.5");
        var actionId = await BookFromUpgradeAsync(projectId, envId, id);

        _f.Clock.Advance(TimeSpan.FromHours(13));
        await _f.Worker().RunDueActionsAsync(TestDb.DefaultOrgId, isSystem: false, CancellationToken.None);

        var stored = await _f.ReadActionAsync(actionId);
        stored.Status.Should().Be(UpgradeActionStatus.Sent);
        stored.UpgradeId.Should().Be(id);
    }

    /// <summary>The 28.3 the environment has lined up, and the 28.5 Business Central also offers it.</summary>
    private static IReadOnlyList<BcEnvironmentUpdate> OnOffer(string selected) =>
    [
        new("28.3", true, selected == "28.3", "scheduled", "GA",
            UpgradeActionTestFixture.ScheduledDate, UpgradeActionTestFixture.LatestDate, false, "Active", null, null),
        new("28.5", true, selected == "28.5", "scheduled", "GA",
            UpgradeActionTestFixture.ScheduledDate, UpgradeActionTestFixture.LatestDate, false, "Active", null, null),
    ];

    /// <summary>
    /// The reported bug: an upgrade to 28.5 started on an environment that had 28.3 lined
    /// up sent 28.3. Start update from an upgrade starts the upgrade's release.
    /// </summary>
    [Fact]
    public async Task Starting_from_an_upgrade_sends_the_upgrades_release_not_the_one_lined_up()
    {
        var (projectId, envId) = await _f.SeedCustomerAsync();
        var id = await CreateAsync();
        await AddAsync(id, envId);
        _f.Admin.OnUpdates = () => OnOffer(selected: _f.Admin.Writes == 0 ? "28.3" : "28.5");

        await using var ctx = _f.Db.NewContext();
        var row = await _f.Svc(ctx).ScheduleUpgradeActionAsync(
            projectId, envId, UpgradeActionKind.RunNow, executeAt: null, upgradeId: id);

        row.Status.Should().Be(UpgradeActionStatus.Sent);
        row.TargetVersion.Should().Be("28.5");
        _f.Admin.Writes.Should().Be(1);
        _f.Admin.SelectedTargetVersion.Should().Be("28.5");
        _f.Admin.SelectedIgnoreUpdateWindow.Should().BeTrue();
    }

    [Fact]
    public async Task A_start_booked_from_an_upgrade_sends_the_upgrades_release_when_it_fires()
    {
        var (projectId, envId) = await _f.SeedCustomerAsync();
        var id = await CreateAsync();
        await AddAsync(id, envId);
        _f.Admin.OnUpdates = () => OnOffer(selected: _f.Admin.Writes == 0 ? "28.3" : "28.5");
        var actionId = await BookFromUpgradeAsync(projectId, envId, id);
        (await _f.ReadActionAsync(actionId)).TargetVersion.Should().Be("28.5");

        _f.Clock.Advance(TimeSpan.FromHours(13));
        await _f.Worker().RunDueActionsAsync(TestDb.DefaultOrgId, isSystem: false, CancellationToken.None);

        (await _f.ReadActionAsync(actionId)).Status.Should().Be(UpgradeActionStatus.Sent);
        _f.Admin.SelectedTargetVersion.Should().Be("28.5");
    }

    /// <summary>
    /// A start booked from an upgrade before starts honoured the upgrade's release carries
    /// the update that was next at the time (28.3). When someone has since lined up 28.5,
    /// the slot must refuse as any booking does (#1234), not switch the environment back.
    /// </summary>
    [Fact]
    public async Task An_older_booking_for_another_release_keeps_the_booked_version_rule()
    {
        var (projectId, envId) = await _f.SeedCustomerAsync();
        var id = await CreateAsync();
        await AddAsync(id, envId);
        _f.Admin.OnUpdates = () => OnOffer(selected: "28.5");
        int actionId;
        await using (var ctx = _f.Db.NewContext())
        {
            var now = _f.Clock.GetUtcNow().UtcDateTime;
            var action = new OeEnvironmentUpgradeAction
            {
                OrganizationId = TestDb.DefaultOrgId, ProjectId = projectId, EnvironmentId = envId, UpgradeId = id,
                Kind = UpgradeActionKind.RunNow, Status = UpgradeActionStatus.Pending, TargetVersion = "28.3",
                RequestedBy = "Anna Jensen", RequestedByUserId = UpgradeActionTestFixture.FlagUserId,
                RequestedAt = now, ExecuteAfter = now.AddHours(1),
            };
            ctx.OeEnvironmentUpgradeActions.Add(action);
            await ctx.SaveChangesAsync();
            actionId = action.Id;
        }

        _f.Clock.Advance(TimeSpan.FromHours(2));
        await _f.Worker().RunDueActionsAsync(TestDb.DefaultOrgId, isSystem: false, CancellationToken.None);

        var stored = await _f.ReadActionAsync(actionId);
        stored.Status.Should().Be(UpgradeActionStatus.Failed);
        stored.Outcome.Should().Contain("not the 28.3 that was booked");
        _f.Admin.Writes.Should().Be(0);
    }

    [Fact]
    public async Task Starting_from_an_upgrade_is_refused_when_its_release_is_not_offered()
    {
        var (projectId, envId) = await _f.SeedCustomerAsync();
        var id = await CreateAsync();
        await AddAsync(id, envId);
        _f.Admin.OnUpdates = () => [OnOffer(selected: "28.3")[0]];

        await using var ctx = _f.Db.NewContext();
        var act = () => _f.Svc(ctx).ScheduleUpgradeActionAsync(
            projectId, envId, UpgradeActionKind.RunNow, executeAt: null, upgradeId: id);

        (await act.Should().ThrowAsync<PlanValidationException>()).Which.Errors["Update"]
            .Should().Contain("doesn't offer 28.5");
        _f.Admin.Writes.Should().Be(0);
    }

    /// <summary>
    /// The list holds Delete back on the same fact <c>DeleteAsync</c> refuses on: an action
    /// row carrying the upgrade's id. A line the list cannot show - its environment gone from
    /// Business Central, so gone from the fleet - still counts, as does a cancelled booking.
    /// </summary>
    [Fact]
    public async Task Anything_started_counts_actions_on_lines_the_list_cannot_show()
    {
        var (projectId, envId) = await _f.SeedCustomerAsync();
        var started = await CreateAsync("Started", "28.5");
        await AddAsync(started, envId);
        await AddActionAsync(started, projectId, envId, UpgradeActionKind.RunNow, UpgradeActionStatus.Cancelled);
        var untouched = await CreateAsync("Untouched", "28.5");
        await using (var ctx = _f.Db.NewContext())
        {
            var env = await ctx.OeProjectEnvironments.SingleAsync(e => e.Id == envId);
            env.MissingSince = DateTime.UtcNow;
            await ctx.SaveChangesAsync();
        }

        await using var read = _f.Db.NewContext();
        var list = await _f.Upgrades(read).ListOpenAsync();

        var s = list.Single(u => u.Id == started);
        s.LineCount.Should().Be(0, "the environment has left the fleet, so the line is not shown");
        s.AnythingStarted.Should().BeTrue();
        list.Single(u => u.Id == untouched).AnythingStarted.Should().BeFalse();
        (await _f.Upgrades(read).GetAsync(started))!.Upgrade.AnythingStarted.Should().BeTrue();
        (await _f.Upgrades(read).CountArchivedAsync()).Should().Be(0);
    }

    [Fact]
    public async Task An_add_refused_by_a_race_does_not_come_back_on_the_pages_next_write()
    {
        var (projectId, raced) = await _f.SeedCustomerAsync();
        var other = await SeedEnvironmentAsync(projectId, "UAT");
        var mine = await CreateAsync("Mine");
        var theirs = await CreateAsync("Theirs");
        await AddAsync(mine, other);
        var otherLine = await LineIdAsync(mine, other);

        // Ann's page keeps one context for the whole visit. Bob puts the environment on his
        // upgrade between her check and her save, so the open-upgrade index refuses it.
        await using var ann = _f.Db.NewContext();
        var raceRun = false;
        ann.SavingChanges += (_, _) =>
        {
            if (raceRun) return;
            raceRun = true;
            using var bob = _f.Db.NewContext();
            bob.OeEnvironmentUpgradeLines.Add(new OeEnvironmentUpgradeLine
            {
                OrganizationId = TestDb.DefaultOrgId, UpgradeId = theirs, EnvironmentId = raced,
                ProjectId = projectId, IsOpen = true, AddedAt = DateTime.UtcNow,
            });
            bob.SaveChanges();
        };
        var add = () => _f.Upgrades(ann).AddLinesAsync(mine, [raced]);
        (await add.Should().ThrowAsync<PlanValidationException>()).Which.Errors.Should().ContainKey("Environments");

        // An unrelated write straight after does not replay the refused insert.
        await _f.Upgrades(ann).SetCheckedAsync(otherLine, true);

        // Bob takes it off his upgrade; Ann's next write still must not add it to hers.
        await using (var bob = _f.Db.NewContext())
        {
            await _f.Upgrades(bob).RemoveLineAsync(await LineIdAsync(theirs, raced));
        }
        await _f.Upgrades(ann).AssignAsync(otherLine, UpgradeActionTestFixture.PlainTeamUserId);

        await using var verify = _f.Db.NewContext();
        (await verify.OeEnvironmentUpgradeLines.AsNoTracking().Where(l => l.UpgradeId == mine)
            .Select(l => l.EnvironmentId).ToListAsync())
            .Should().Equal([other], "Ann was told the add was refused");
    }

    // ── Several lines at once (#1265) ───────────────────────────────────

    [Fact]
    public async Task Removing_several_lines_takes_off_the_free_ones_and_names_the_one_that_stays()
    {
        var (projectId, free) = await _f.SeedCustomerAsync();
        var acted = await SeedEnvironmentAsync(projectId, "UAT");
        var id = await CreateAsync();
        await AddAsync(id, free, acted);
        var freeLine = await LineIdAsync(id, free);
        var actedLine = await LineIdAsync(id, acted);
        await BookFromUpgradeAsync(projectId, acted, id);

        UpgradeLinesChangeResult result;
        await using (var ctx = _f.Db.NewContext())
            result = await _f.Upgrades(ctx).RemoveLinesAsync(id, [actedLine, freeLine]);

        result.Changed.Should().Equal(freeLine);
        result.Refused[actedLine.ToString()].Should().Contain("UAT").And.Contain("stays on it");
        await using var verify = _f.Db.NewContext();
        (await verify.OeEnvironmentUpgradeLines.AsNoTracking().Select(l => l.Id).ToListAsync()).Should().Equal(actedLine);
    }

    [Fact]
    public async Task Assigning_several_lines_assigns_the_allowed_and_names_the_solution_it_refused()
    {
        var (_, allowedEnv) = await _f.SeedCustomerAsync();
        var (otherProject, otherEnv) = await SeedCustomerWithoutUpdateTeamAsync(ProjectVisibility.Public);
        var id = await CreateAsync();
        await AddAsync(id, allowedEnv);
        await AddLineDirectlyAsync(id, otherProject, otherEnv);
        var allowedLine = await LineIdAsync(id, allowedEnv);
        var otherLine = await LineIdAsync(id, otherEnv);

        UpgradeLinesChangeResult result;
        await using (var ctx = _f.Db.NewContext())
            result = await _f.Upgrades(ctx).AssignLinesAsync(id, [allowedLine, otherLine], UpgradeActionTestFixture.PlainTeamUserId);

        result.Changed.Should().Equal(allowedLine);
        result.Refused[otherLine.ToString()].Should().Contain("CRONUS Sverige");
        await using var verify = _f.Db.NewContext();
        var assignees = await verify.OeEnvironmentUpgradeLines.AsNoTracking().ToDictionaryAsync(l => l.Id, l => l.AssigneeUserId);
        assignees[allowedLine].Should().Be(UpgradeActionTestFixture.PlainTeamUserId);
        assignees[otherLine].Should().BeNull("a refused line is left as it was");
    }

    [Fact]
    public async Task Assigning_several_lines_to_someone_from_another_organisation_is_refused_outright()
    {
        var (_, envId) = await _f.SeedCustomerAsync();
        var id = await CreateAsync();
        await AddAsync(id, envId);
        var lineId = await LineIdAsync(id, envId);
        var stranger = await SeedOtherOrganisationUserAsync();

        await using var ctx = _f.Db.NewContext();
        var act = () => _f.Upgrades(ctx).AssignLinesAsync(id, [lineId], stranger);

        (await act.Should().ThrowAsync<PlanValidationException>()).Which.Errors.Should().ContainKey("Assignee");
    }

    // ── Permission refusals on whole-upgrade moves (#1276) ──────────────
    // Every move that changes all of an upgrade's lines needs the grant on each line's
    // solution, including lines on a solution the caller cannot even see.

    [Fact]
    public async Task Marking_done_is_refused_without_the_grant_on_every_line()
    {
        var id = await UpgradeWithLineWithoutGrantAsync(ProjectVisibility.Public);

        await using var ctx = _f.Db.NewContext();
        await ((Func<Task>)(() => _f.Upgrades(ctx).CloseAsync(id))).Should().ThrowAsync<ProjectAccessDeniedException>();

        await using var verify = _f.Db.NewContext();
        (await verify.OeEnvironmentUpgrades.AsNoTracking().SingleAsync(u => u.Id == id)).ClosedAt.Should().BeNull();
    }

    [Fact]
    public async Task Marking_done_is_refused_when_a_line_sits_on_a_private_solution_the_caller_cannot_see()
    {
        var id = await UpgradeWithLineWithoutGrantAsync(ProjectVisibility.Private);

        await using var ctx = _f.Db.NewContext();
        await ((Func<Task>)(() => _f.Upgrades(ctx).CloseAsync(id))).Should().ThrowAsync<ProjectAccessDeniedException>(
            "a line the caller cannot see still belongs to the upgrade they would close");
    }

    [Fact]
    public async Task Reopening_is_refused_without_the_grant_on_every_line()
    {
        var id = await UpgradeWithLineWithoutGrantAsync(ProjectVisibility.Public);
        await SetClosedAsync(id);

        await using var ctx = _f.Db.NewContext();
        await ((Func<Task>)(() => _f.Upgrades(ctx).ReopenAsync(id))).Should().ThrowAsync<ProjectAccessDeniedException>();

        await using var verify = _f.Db.NewContext();
        (await verify.OeEnvironmentUpgrades.AsNoTracking().SingleAsync(u => u.Id == id)).ClosedAt.Should().NotBeNull();
    }

    [Fact]
    public async Task Deleting_is_refused_without_the_grant_on_every_line()
    {
        var id = await UpgradeWithLineWithoutGrantAsync(ProjectVisibility.Private);

        await using var ctx = _f.Db.NewContext();
        await ((Func<Task>)(() => _f.Upgrades(ctx).DeleteAsync(id))).Should().ThrowAsync<ProjectAccessDeniedException>();

        await using var verify = _f.Db.NewContext();
        (await verify.OeEnvironmentUpgrades.AsNoTracking().AnyAsync(u => u.Id == id)).Should().BeTrue();
    }

    [Fact]
    public async Task A_second_pass_is_refused_without_the_grant_on_a_leftover_line()
    {
        var id = await UpgradeWithLineWithoutGrantAsync(ProjectVisibility.Public);
        await SetClosedAsync(id);

        await using var ctx = _f.Db.NewContext();
        await ((Func<Task>)(() => _f.Upgrades(ctx).CreateFromLeftoversAsync(id, "28.5 stragglers")))
            .Should().ThrowAsync<ProjectAccessDeniedException>();

        await using var verify = _f.Db.NewContext();
        (await verify.OeEnvironmentUpgrades.AsNoTracking().CountAsync()).Should().Be(1, "no second upgrade was made");
    }

    // ── Helpers ─────────────────────────────────────────────────────────

    /// <summary>
    /// An open upgrade holding one line the caller may manage and one on a solution with no
    /// update team, written straight to the table the way a colleague with the grant would
    /// have added it.
    /// </summary>
    private async Task<int> UpgradeWithLineWithoutGrantAsync(ProjectVisibility visibility)
    {
        var (_, allowedEnv) = await _f.SeedCustomerAsync();
        var (otherProject, otherEnv) = await SeedCustomerWithoutUpdateTeamAsync(visibility);
        var id = await CreateAsync();
        await AddAsync(id, allowedEnv);
        await AddLineDirectlyAsync(id, otherProject, otherEnv);
        return id;
    }

    private async Task AddLineDirectlyAsync(int upgradeId, int projectId, int environmentId)
    {
        await using var ctx = _f.Db.NewContext();
        ctx.OeEnvironmentUpgradeLines.Add(new OeEnvironmentUpgradeLine
        {
            OrganizationId = TestDb.DefaultOrgId, UpgradeId = upgradeId, EnvironmentId = environmentId,
            ProjectId = projectId, IsOpen = true, AddedAt = DateTime.UtcNow,
        });
        await ctx.SaveChangesAsync();
    }

    /// <summary>Marks an upgrade done straight in the table, past the grant the service would ask for.</summary>
    private async Task SetClosedAsync(int upgradeId)
    {
        await using var ctx = _f.Db.NewContext();
        var upgrade = await ctx.OeEnvironmentUpgrades.Include(u => u.Lines).SingleAsync(u => u.Id == upgradeId);
        upgrade.ClosedAt = DateTime.UtcNow;
        foreach (var line in upgrade.Lines) line.IsOpen = false;
        await ctx.SaveChangesAsync();
    }

    /// <summary>A real, active user in the second organisation.</summary>
    private async Task<int> SeedOtherOrganisationUserAsync()
    {
        const int userId = 9790;
        await using var ctx = _f.Db.NewContext();
        ctx.Users.Add(new User
        {
            Id = userId, OrganizationId = TestDb.OtherOrgId, Email = "someone@fabrikam.example", PasswordHash = "x",
            DisplayName = "Someone Else", Role = UserRole.Editor, Status = UserStatus.Active, CreatedAt = DateTime.UtcNow,
        });
        await ctx.SaveChangesAsync();
        return userId;
    }

    private async Task<int> CreateAsync(string name = "28.5 in November 2026", string version = "28.5", string? note = null)
    {
        await using var ctx = _f.Db.NewContext();
        return await _f.Upgrades(ctx).CreateAsync(name, version, null, note);
    }

    private async Task<AddUpgradeLinesResult> AddAsync(int upgradeId, params int[] environmentIds)
    {
        await using var ctx = _f.Db.NewContext();
        return await _f.Upgrades(ctx).AddLinesAsync(upgradeId, environmentIds);
    }

    private async Task CloseAsync(int upgradeId)
    {
        await using var ctx = _f.Db.NewContext();
        await _f.Upgrades(ctx).CloseAsync(upgradeId);
    }

    private async Task<int> LineIdAsync(int upgradeId, int environmentId)
    {
        await using var ctx = _f.Db.NewContext();
        return await ctx.OeEnvironmentUpgradeLines.AsNoTracking()
            .Where(l => l.UpgradeId == upgradeId && l.EnvironmentId == environmentId)
            .Select(l => l.Id)
            .SingleAsync();
    }

    /// <summary>Books a Start update for twelve hours out from the upgrade, through the real service.</summary>
    private async Task<int> BookFromUpgradeAsync(int projectId, int environmentId, int upgradeId)
    {
        await using var ctx = _f.Db.NewContext();
        var row = await _f.Svc(ctx).ScheduleUpgradeActionAsync(
            projectId, environmentId, UpgradeActionKind.RunNow,
            _f.Clock.GetUtcNow().AddHours(12), upgradeId: upgradeId);
        return row.Id;
    }

    /// <summary>An action row in a given state, written straight to the table, for a derived-state setup.</summary>
    private async Task AddActionAsync(
        int upgradeId, int projectId, int environmentId, UpgradeActionKind kind, UpgradeActionStatus status)
    {
        var now = _f.Clock.GetUtcNow().UtcDateTime;
        await using var ctx = _f.Db.NewContext();
        ctx.OeEnvironmentUpgradeActions.Add(new OeEnvironmentUpgradeAction
        {
            OrganizationId = TestDb.DefaultOrgId, ProjectId = projectId, EnvironmentId = environmentId,
            UpgradeId = upgradeId, Kind = kind, Status = status, RequestedBy = "Anna Jensen",
            RequestedAt = now, ExecuteAfter = now, SentAt = now,
        });
        await ctx.SaveChangesAsync();
    }

    private async Task<int> SeedEnvironmentAsync(int projectId, string name)
    {
        await using var ctx = _f.Db.NewContext();
        var env = new OeProjectEnvironment
        {
            OrganizationId = TestDb.DefaultOrgId, ProjectId = projectId, Name = name, Type = "Sandbox",
            ApplicationFamily = "BusinessCentral", Status = "Active", Version = "27.5.12345.0",
            FetchedAt = DateTime.UtcNow,
        };
        ctx.OeProjectEnvironments.Add(env);
        await ctx.SaveChangesAsync();
        return env.Id;
    }

    private async Task SetVersionAsync(int environmentId, string version)
    {
        await using var ctx = _f.Db.NewContext();
        var env = await ctx.OeProjectEnvironments.SingleAsync(e => e.Id == environmentId);
        env.Version = version;
        await ctx.SaveChangesAsync();
    }

    /// <summary>A customer with no team assigned: the acting user holds the grant nowhere on it.</summary>
    private async Task<(int ProjectId, int EnvironmentId)> SeedCustomerWithoutUpdateTeamAsync(ProjectVisibility visibility)
    {
        await using var ctx = _f.Db.NewContext();
        var project = new OeProject
        {
            OrganizationId = TestDb.DefaultOrgId, Name = "CRONUS Sverige",
            CreatedByUserId = UpgradeActionTestFixture.OwnerUserId, Visibility = visibility,
            CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
        };
        ctx.OeProjects.Add(project);
        await ctx.SaveChangesAsync();
        var env = new OeProjectEnvironment
        {
            OrganizationId = TestDb.DefaultOrgId, ProjectId = project.Id, Name = "Production", Type = "Production",
            ApplicationFamily = "BusinessCentral", Status = "Active", Version = "27.5.12345.0",
            FetchedAt = DateTime.UtcNow,
        };
        ctx.OeProjectEnvironments.Add(env);
        await ctx.SaveChangesAsync();
        return (project.Id, env.Id);
    }
}
