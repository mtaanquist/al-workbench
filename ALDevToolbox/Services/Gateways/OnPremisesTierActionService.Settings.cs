using System.Text.Json;
using ALDevToolbox.Domain.Entities;
using ALDevToolbox.Domain.Entities.ObjectExplorer;
using ALDevToolbox.Domain.ValueObjects;
using ALDevToolbox.Services.ObjectExplorer;
using ALWorkbench.Gateway.Contracts;
using Microsoft.EntityFrameworkCore;

namespace ALDevToolbox.Services.Gateways;

/// <summary>
/// What the Server settings tab offers for changing settings (#1796).
/// </summary>
/// <param name="CanManage">The person manages the Solution, so may change settings.</param>
/// <param name="Changeable">The keys the customer's gateway settings let AL Workbench change on this tier.</param>
/// <param name="Unavailable">Why nothing can be changed right now; null when a change can be sent.</param>
/// <param name="RestartUnavailable">Why the tier cannot be restarted with the change; null when it can.</param>
/// <param name="IsProduction">A change reaches Production, so the form asks again before sending.</param>
public sealed record ServerSettingChangeView(
    bool CanManage,
    IReadOnlySet<string> Changeable,
    string? Unavailable,
    string? RestartUnavailable,
    bool IsProduction);

public sealed partial class OnPremisesTierActionService
{
    /// <summary>The permission that shares the settings; a change starts from the value it showed.</summary>
    public const string ServerSettingsPermission = "server_settings";

    /// <summary>
    /// What the Server settings tab offers for changing settings on <paramref name="environmentId"/>,
    /// or null when it is not a linked on-premises environment. Throws
    /// <see cref="ProjectAccessDeniedException"/> when the person may not see its Solution.
    /// </summary>
    public async Task<ServerSettingChangeView?> GetSettingChangeViewAsync(int environmentId, CancellationToken ct = default)
    {
        var env = await EnvironmentAsync(environmentId, ct);
        if (env is null) return null;
        await _access.EnsureCanViewAsync(env.ProjectId, ct);
        var facts = await OnPremisesDeployFacts.LoadAsync(_db, environmentId, ct);
        if (facts is null || facts.EnvironmentUnlinked) return null;
        var canManage = await _access.CanManageAsync(env.ProjectId, env.CreatedBy, ct);
        var changeable = Changeable(facts);
        var unavailable = SettingRefusal(facts) ?? SettingHoursRefusal(facts);
        var restart = await SettingRestartRefusalAsync(facts, forDialog: true, ct);
        var plan = await PlanAsync(env, facts, ServiceTierAction.Restart, forDialog: true, ct);
        return new ServerSettingChangeView(canManage, changeable, unavailable, restart, plan.IsProduction);
    }

    /// <summary>
    /// Sends one setting change to the environment's service tier through its gateway, records
    /// it in the environment's history and the audit log (key, old and new value), and wakes the
    /// gateway. <paramref name="expected"/> is the value the person was shown: the change is
    /// refused here when the tier has been read with another value since, and by the gateway
    /// when the tier has another value when it gets there. Returns the history row's id.
    /// </summary>
    /// <exception cref="ProjectAccessDeniedException">The person may not manage the Solution.</exception>
    /// <exception cref="PlanValidationException">
    /// Keyed <c>value</c> for a value that cannot be set, <c>expected</c> when the value has
    /// changed since the person read it, <c>restart</c> when the tier cannot be restarted, and
    /// <c>environment</c> for anything about the environment, its gateway or the customer's
    /// settings. Nothing is recorded or sent.
    /// </exception>
    public async Task<int> RequestSettingChangeAsync(int environmentId, string key, string expected, string value, bool restart,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        var orgId = _orgContext.CurrentOrganizationId
            ?? throw new InvalidOperationException("No organization in scope; server setting change made outside an authenticated request.");
        expected ??= string.Empty;
        value ??= string.Empty;
        key = key.Trim();
        var env = await EnvironmentAsync(environmentId, ct) ?? throw new PlanValidationException(new Dictionary<string, string>
        {
            ["environment"] = "That environment no longer exists, or is not an on-premises one.",
        });
        await _access.EnsureCanManageAsync(env.ProjectId, env.CreatedBy, ct);
        var facts = await OnPremisesDeployFacts.LoadAsync(_db, environmentId, ct)
            ?? throw new PlanValidationException(new Dictionary<string, string> { ["environment"] = "That environment no longer exists." });

        if (SettingRefusal(facts) is { } refusal)
        {
            throw new PlanValidationException(new Dictionary<string, string> { ["environment"] = refusal });
        }
        if (!Changeable(facts).Contains(key))
        {
            throw new PlanValidationException(new Dictionary<string, string>
            {
                ["environment"] = $"{OnPremisesDeployFacts.NotAllowed}: {key} is not one of the settings AL Workbench may change on {facts.TierName}. Ask the customer's IT to add it.",
            });
        }
        // The gateway checks the change hours when the change reaches it; refused here, the
        // person hears it now rather than from a failed row in the history.
        if (SettingHoursRefusal(facts) is { } hoursRefusal)
        {
            throw new PlanValidationException(new Dictionary<string, string> { ["environment"] = hoursRefusal });
        }
        if (GatewayServerSettingParameters.Problem(key, value) is { } problem)
        {
            throw new PlanValidationException(new Dictionary<string, string> { ["value"] = problem });
        }
        if (string.Equals(value, expected, StringComparison.Ordinal))
        {
            throw new PlanValidationException(new Dictionary<string, string> { ["value"] = "That is the value it already has." });
        }
        var stored = await StoredSettingAsync(facts, key, ct);
        if (stored is null)
        {
            throw new PlanValidationException(new Dictionary<string, string>
            {
                ["environment"] = $"The gateway has not reported {key} for {facts.TierName}, so its value is not known. Wait for its next reading, then try again.",
            });
        }
        // Spelled as the tier spells it: the gateway writes only an exact match.
        key = stored.Key;
        if (stored.Withheld || GatewayServerSettingSecrets.IsSecret(key))
        {
            throw new PlanValidationException(new Dictionary<string, string> { ["value"] = $"{key} holds a secret, and AL Workbench never changes secrets." });
        }
        if (!string.Equals(stored.Value ?? string.Empty, expected, StringComparison.Ordinal))
        {
            throw new PlanValidationException(new Dictionary<string, string>
            {
                ["expected"] = $"{key} has been read again since you opened this, and is now {Quoted(stored.Value)}. Look at the value again, then try again.",
            });
        }
        if (expected.Length >= GatewayServerSettingParameters.MaxValueChars)
        {
            // The inventory cuts longer values, so what was shown may not be the whole value.
            throw new PlanValidationException(new Dictionary<string, string> { ["value"] = $"{key} is too long to change from AL Workbench. Change it on the server instead." });
        }
        if (restart && await SettingRestartRefusalAsync(facts, forDialog: false, ct) is { } cannotRestart)
        {
            throw new PlanValidationException(new Dictionary<string, string> { ["restart"] = cannotRestart });
        }

        var plan = await PlanAsync(env, facts, ServiceTierAction.Restart, forDialog: false, ct);
        var parameters = new GatewayServerSettingParameters
        {
            Machine = facts.Machine!,
            Instance = facts.InstanceName!,
            Key = key,
            Expected = expected,
            Value = value,
            Restart = restart,
        }.ToParameters();
        var words = restart ? $"Change server setting {key} and restart service tier" : $"Change server setting {key}";
        var audit = new Dictionary<string, object?>
        {
            ["Setting"] = key,
            ["OldValue"] = expected,
            ["NewValue"] = value,
            ["Restart"] = restart,
        };
        var id = await SendCommandAsync(orgId, env, facts, GatewayVerb.ChangeServerSetting, UpgradeActionKind.ChangeServerSetting,
            words, parameters, [facts.TierName], plan.SolutionName, audit, bookedRowId: null, ct);
        _logger.LogInformation(
            "Server setting {Setting} change asked for on environment {EnvironmentId} ({Tier}), restart {Restart}: history row {ActionId}.",
            key, environmentId, facts.TierName, restart, id);
        return id;
    }

    /// <summary>The keys the tier's <c>change_settings</c> lists, as the gateway last reported them.</summary>
    private static IReadOnlySet<string> Changeable(OnPremisesDeployFacts facts) =>
        facts.Policy is { State: GatewayPolicyStates.Valid } policy && PolicyEntry(policy, facts.TierName) is { } entry
            && entry.Allow.Contains(ServerSettingsPermission, StringComparer.OrdinalIgnoreCase)
            ? (entry.ChangeSettings ?? []).Where(k => !string.IsNullOrWhiteSpace(k)).Select(k => k.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Why no setting can be changed now, in the order the gateway would refuse; null when one
    /// can. The tier action rules up to the settings file, without <c>service_control</c>.
    /// </summary>
    private string? SettingRefusal(OnPremisesDeployFacts facts)
    {
        if (facts.EnvironmentUnlinked)
        {
            return $"{facts.EnvironmentName} is no longer linked to a service tier. An administrator can link it again on the Solution's Environments tab.";
        }
        if (facts.InstanceMissing)
        {
            return $"The gateway no longer reports {facts.TierName}, so its settings can't be changed from here. Ask the customer's IT to check the gateway.";
        }
        switch (facts.GatewayStatusAt(Now))
        {
            case GatewayStatus.Online:
                break;
            case GatewayStatus.Revoked:
                return $"The gateway {facts.GatewayName} has been revoked. An administrator can set up a gateway under Administration → Gateways.";
            case GatewayStatus.WaitingForApproval:
                return $"The gateway {facts.GatewayName} is waiting for an administrator to approve it under Administration → Gateways.";
            default:
                return "The gateway is offline, so it can't reach the service tier. Ask the customer's IT to check that the gateway service is running"
                    + (string.IsNullOrWhiteSpace(facts.GatewayMachine) ? "" : $" on {facts.GatewayMachine}")
                    + ", then try again.";
        }
        if (facts.Policy is not { State: GatewayPolicyStates.Valid })
        {
            return $"{OnPremisesDeployFacts.NotAllowed}: the gateway's settings file is missing or has mistakes, so the gateway only reads until the customer's IT corrects it.";
        }
        return null;
    }

    /// <summary>
    /// Why a change sent now would be refused by the tier's change hours, as the gateway reads
    /// them in its own time zone; null inside them, or when the hours or the zone are not known.
    /// </summary>
    private string? SettingHoursRefusal(OnPremisesDeployFacts facts)
    {
        if (GatewayZone(facts) is not { } zone) return null;
        var local = TimeOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(Now, zone));
        return AllChangeHours(facts, [facts.TierName]).FirstOrDefault(h => !h.Contains(local)) is { } hours
            ? $"The customer's gateway allows changes to {facts.TierName} only from {hours.StartText} to {hours.EndText}, its local time. Try again in that window."
            : null;
    }

    /// <summary>
    /// Why the tier cannot be restarted along with a change; null when it can. The rules of a
    /// single-tier restart: <c>service_control</c>, nothing else working on the tier, and the
    /// shared rule.
    /// </summary>
    private async Task<string?> SettingRestartRefusalAsync(OnPremisesDeployFacts facts, bool forDialog, CancellationToken ct)
    {
        var group = await RestartGroupPlan.LoadAsync(_db, facts, ct);
        var tier = await RestartGroupPlan.LoadForTierAsync(_db, facts, ct);
        var pending = await PendingAsync(facts, ct);
        return Refusal(ServiceTierAction.Restart, facts, group, tier, pending, forDialog);
    }

    /// <summary>The setting as the gateway last read it for the tier; null when it was not reported.</summary>
    private async Task<GatewayServerSetting?> StoredSettingAsync(OnPremisesDeployFacts facts, string key, CancellationToken ct)
    {
        if (facts.InstanceId is not { } instanceId) return null;
        var json = await _db.GatewayInstances.AsNoTracking()
            .Where(i => i.Id == instanceId)
            .Select(i => i.ServerSettingsJson)
            .FirstOrDefaultAsync(ct);
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            return JsonSerializer.Deserialize<List<GatewayServerSetting>>(json)?
                .LastOrDefault(s => s is not null && string.Equals(s.Key, key, StringComparison.OrdinalIgnoreCase));
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string Quoted(string? value) => string.IsNullOrEmpty(value) ? "empty" : $"'{value}'";
}
