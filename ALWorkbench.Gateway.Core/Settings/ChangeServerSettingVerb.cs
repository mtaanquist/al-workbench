using System.Text.Json;
using System.Text.Json.Nodes;
using ALWorkbench.Gateway.Contracts;
using ALWorkbench.Gateway.Core.Policy;
using ALWorkbench.Gateway.Core.PowerShell;
using ALWorkbench.Gateway.Core.RestartGroup;

namespace ALWorkbench.Gateway.Core.Settings;

/// <summary>
/// The <c>change-server-setting</c> verb (#1796): changes one server setting of one tier, when
/// its value is still the one AL Workbench showed, then restarts the tier if the command asks
/// and reads the tier again so the new value shows at once. In that order, and each step only
/// after the one before went through: a setting that was not written restarts nothing.
///
/// <para><b>Before anything runs.</b> The policy check (<see cref="PolicyEnforcer"/>) needs
/// <c>server_settings</c> on the tier, the key listed in its <c>change_settings</c>, and
/// <c>service_control</c> for a restart. This verb checks it again, then that neither the key
/// nor the value holds a secret (<see cref="GatewayServerSettingParameters.Problem"/>) and that
/// the tier is on this computer. The script then refuses when the tier's value is no longer the
/// one the person saw. See <c>.design/on-prem-gateway.md</c>, "Changing server settings, as built".</para>
/// </summary>
public sealed class ChangeServerSettingVerb : ICommandExecutor
{
    private readonly IGatewayPolicy _policy;
    private readonly PowerShellRunner _runner;
    private readonly IServiceTierLocator _locator;
    private readonly string _machineName;
    private readonly RestartGroupRunner _restarts;

    public ChangeServerSettingVerb(IGatewayPolicy policy, PowerShellRunner runner, IServiceTierLocator locator, string machineName, RestartGroupRunner restarts)
    {
        _policy = policy;
        _runner = runner;
        _locator = locator;
        _machineName = machineName;
        _restarts = restarts;
    }

    public async Task<GatewayCommandOutcome> ExecuteAsync(GatewayCommandContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);
        var command = context.Command;
        if (command.Verb != GatewayVerb.ChangeServerSetting)
        {
            return Refuse($"The gateway sent a '{GatewayVerbs.ToWire(command.Verb)}' command to the change-server-setting verb.");
        }
        var decision = _policy.Check(command);
        if (!decision.Allowed) return Refuse(decision.Reason ?? "Not allowed by the customer's gateway settings.");
        var request = PolicyRequest.FromCommand(command, out var problem);
        if (request?.Target is null || request.Setting is not { } setting)
        {
            return Refuse(problem ?? "The command does not say which service tier and setting it is for.");
        }
        var judged = decision.Policy ?? _policy.InForce;
        var tier = judged.Find(request.Target);
        if (tier is null) return Refuse($"{request.Target} is not listed in the customer's gateway settings (gateway.toml).");
        if (GatewayServerSettingParameters.Problem(setting.Key, setting.Value) is { } refused) return Refuse(refused);
        if (!string.Equals(tier.Tier.Machine, _machineName, StringComparison.OrdinalIgnoreCase))
        {
            return Refuse($"{tier.Tier} is on another computer. This version of the gateway changes settings only on the service tiers on its own computer ({_machineName}).");
        }
        var install = _locator.Find(tier.Tier.Instance);
        if (install is null)
        {
            return Refuse($"There is no Business Central service for {tier.Tier.Instance} on {_machineName} (no Windows service {ServiceTierInstall.ServiceName(tier.Tier.Instance)}).");
        }

        // 1. Change it, only if the tier still has the value the person saw.
        var shell = new PowerShellTarget(PowerShellChoice.For(tier.PowerShell, install.Version), install.ServiceFolder);
        if (_runner.ModuleProblems(ServerSettingScript.Change, shell) is { Count: > 0 } unsafeModule)
        {
            return Refuse("Someone other than administrators can change the Business Central administration module the gateway would load for this tier, so it does not run anything there. "
                + string.Join(" ", unsafeModule));
        }
        context.Progress($"Changing {setting.Key} on {tier.Tier}.");
        PowerShellResult ran;
        try
        {
            ran = await _runner.RunAsync(ServerSettingScript.Change, shell,
                ServerSettingScript.Parameters(tier.Tier.Instance, setting.Key, setting.Expected, setting.Value),
                ServerSettingScript.Timeout, context.Progress, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return GatewayCommandOutcome.Failure(
                $"It is not known whether {setting.Key} was changed: the command was stopped before Business Central answered. Nothing was restarted. Check the value on the Server settings tab once the service tier has been read again.",
                new GatewayServerSettingResult { Key = setting.Key }.ToJson());
        }
        var entry = ran.Succeeded ? ran.Output.OfType<JsonObject>().FirstOrDefault() : null;
        var before = Shown(setting.Key, Text(entry?["before"]));
        if (entry is null || entry["ok"]?.GetValueKind() is not (JsonValueKind.True or JsonValueKind.False))
        {
            return GatewayCommandOutcome.Failure(
                $"It is not known whether {setting.Key} was changed: "
                + (ran.TimedOut ? "it did not finish in time and was stopped" : "PowerShell ended before it said how it went (" + (ran.Error ?? "no reason given").TrimEnd('.') + ")")
                + ". Nothing was restarted.",
                new GatewayServerSettingResult { Key = setting.Key }.ToJson());
        }
        if (entry["conflict"]?.GetValueKind() == JsonValueKind.True)
        {
            context.Progress($"FAILED {setting.Key} on {tier.Tier} has changed since AL Workbench last read it. Nothing was changed.");
            await RefreshAsync(context, tier.Tier, ct).ConfigureAwait(false);
            return GatewayCommandOutcome.Failure(
                $"{setting.Key} has been changed on the service tier since AL Workbench last read it, so nothing was changed. Look at the value again, then try again.",
                new GatewayServerSettingResult { Key = setting.Key, Before = before, After = before, Conflict = true }.ToJson());
        }
        if (entry["ok"]!.GetValueKind() != JsonValueKind.True)
        {
            var why = Text(entry["error"]) ?? "Business Central gave no reason.";
            // Its message can quote the configuration; never one that carries a credential.
            if (GatewayServerSettingSecrets.IsSecret("Message", why)) why = "Its message is not shown because it looked like it held a password or a key.";
            context.Progress($"FAILED Business Central did not change {setting.Key}: {why}");
            return GatewayCommandOutcome.Failure(
                $"Business Central did not change {setting.Key}: {why} Nothing was restarted.",
                new GatewayServerSettingResult { Key = setting.Key, Before = before }.ToJson());
        }
        var after = Shown(setting.Key, Text(entry["after"]));
        context.Progress($"Changed {setting.Key} on {tier.Tier}.");
        if (Text(entry["error"]) is { } readBack) context.Progress(readBack);

        // 2. Restart, under the settings as they are now, so a file changed in between
        // (change hours, a tier taken out, read-only) stops it as it would stop a new command.
        GatewayServiceTierResult? restart = null;
        string? restartRefusal = null;
        if (setting.Restart)
        {
            var again = _policy.Check(command);
            var policy = again.Policy ?? _policy.InForce;
            if (!again.Allowed)
            {
                restartRefusal = "the customer's gateway settings no longer allow it: " + (again.Reason ?? "no reason given").TrimEnd('.') + ".";
            }
            else if (policy.Find(tier.Tier) is null)
            {
                restartRefusal = $"{tier.Tier} is no longer listed in the customer's gateway settings.";
            }
            else
            {
                context.Progress($"Restarting {tier.Tier}, as asked, so the change takes effect.");
                restart = await _restarts.RunTierActionAsync(policy, tier.Tier, GatewayServiceTierActions.Restart, context.Progress, ct, command.Id).ConfigureAwait(false);
            }
        }

        // 3. Read the tier again, so AL Workbench shows the new value straight away.
        await RefreshAsync(context, tier.Tier, ct).ConfigureAwait(false);

        var result = new GatewayServerSettingResult { Key = setting.Key, Before = before, After = after, Changed = true, Restart = restart }.ToJson();
        if (restartRefusal is not null)
        {
            context.Progress("FAILED Not restarted: " + restartRefusal);
            return GatewayCommandOutcome.Failure($"{setting.Key} was changed, but the service tier was not restarted: {restartRefusal} It uses the new value once it is restarted.", result);
        }
        if (restart is { Done: false })
        {
            return GatewayCommandOutcome.Failure(
                $"{setting.Key} was changed, but the service tier did not restart: {restart.Message ?? "the gateway did not say why."} It uses the new value once it is restarted.",
                result);
        }
        return GatewayCommandOutcome.Success(result);
    }

    private static async Task RefreshAsync(GatewayCommandContext context, TierRef tier, CancellationToken ct)
    {
        if (context.RefreshInventory is null || ct.IsCancellationRequested) return;
        var problem = await context.RefreshInventory(tier, ct).ConfigureAwait(false);
        if (problem is not null) context.Progress($"Could not read {tier} again: {problem} It is read again within 15 minutes.");
    }

    /// <summary>
    /// A value as it may leave the customer's server: null when it looks like a secret (the
    /// tier's value may have been changed to one since it was read), and cut as the inventory
    /// cuts it.
    /// </summary>
    private static string? Shown(string key, string? value)
    {
        if (value is null || GatewayServerSettingSecrets.IsSecret(key, value)) return null;
        var trimmed = value.Trim();
        return trimmed.Length > GatewayServerSettingParameters.MaxValueChars ? trimmed[..GatewayServerSettingParameters.MaxValueChars] : trimmed;
    }

    private static string? Text(JsonNode? node) =>
        node is JsonValue value && value.GetValueKind() == JsonValueKind.String ? value.GetValue<string>() : null;

    private static GatewayCommandOutcome Refuse(string message) => GatewayCommandOutcome.Failure(message + " Nothing was changed.");
}
