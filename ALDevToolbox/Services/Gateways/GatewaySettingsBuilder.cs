using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using ALWorkbench.Gateway.Contracts;

namespace ALDevToolbox.Services.Gateways;

/// <summary>
/// One service tier in the settings builder (#1782): the <c>[[instance]]</c> section it
/// will write, as form fields. Lists a person types (tenants, publishers, signers) are one
/// per line, as they are typed.
/// </summary>
public sealed class GatewaySettingsTier
{
    public string Machine { get; set; } = string.Empty;
    public string Instance { get; set; } = string.Empty;
    public string Environment { get; set; } = GatewaySettingsBuilder.Production;
    public HashSet<string> Allow { get; set; } = new(StringComparer.Ordinal) { GatewaySettingsBuilder.Inventory };

    /// <summary>Start of the change hours (<c>HH:mm</c>); empty with <see cref="ChangeTo"/> for any time.</summary>
    public string ChangeFrom { get; set; } = string.Empty;

    /// <summary>End of the change hours (<c>HH:mm</c>), outside the window.</summary>
    public string ChangeTo { get; set; } = string.Empty;

    public string Tenants { get; set; } = GatewaySettingsBuilder.DefaultTenant;
    public string Publishers { get; set; } = string.Empty;
    public bool AllowUnsigned { get; set; }
    public string Signers { get; set; } = string.Empty;
    public bool AllowForceSync { get; set; }

    /// <summary>The server settings AL Workbench may change (#1796), one key per line; only written with <c>server_settings</c>.</summary>
    public string ChangeSettings { get; set; } = string.Empty;
    public string Scope { get; set; } = "tenant";

    /// <summary><c>5.1</c>, <c>7</c>, or empty to let the gateway choose.</summary>
    public string PowerShell { get; set; } = string.Empty;

    /// <summary>What the gateway last reported about the tier, for the form's caption; null for one typed in here.</summary>
    public GatewayInstanceRow? Reported { get; set; }

    /// <summary>The tier's key, <c>machine/instance</c> in lower case: what makes two tiers the same one.</summary>
    public string Key => GatewaySettingsBuilder.TierKey(Machine, Instance);

    /// <summary>
    /// How databases refer to the tier within the form. Not <see cref="Key"/>: a tier typed in
    /// here changes its key with every keystroke, and a database must keep pointing at it.
    /// </summary>
    public string Id { get; } = Guid.NewGuid().ToString("N");
}

/// <summary>One <c>[[database]]</c> section: tiers that share a database.</summary>
public sealed class GatewaySettingsDatabase
{
    public string Name { get; set; } = string.Empty;

    /// <summary>The <see cref="GatewaySettingsTier.Id"/> of the tier that publishes for the database.</summary>
    public string PublishOn { get; set; } = string.Empty;

    /// <summary>The ids of the other tiers restarted after an install or a licence import. The publishing tier always restarts and is not listed here.</summary>
    public HashSet<string> Restart { get; set; } = new(StringComparer.Ordinal);

    public string RestartMode { get; set; } = "stop-all-then-start-all";
    public bool SharedRestart { get; set; }

    /// <summary><c>NavDatabase</c>, <c>Master</c>, <c>Default</c>, <c>Tenant</c>, or empty for no licence imports.</summary>
    public string LicenceTarget { get; set; } = string.Empty;

    public string Before { get; set; } = string.Empty;
    public string After { get; set; } = string.Empty;
}

/// <summary>How the gateway reaches another computer: a <c>[[machine]]</c> section.</summary>
public sealed class GatewaySettingsMachine
{
    public string Name { get; set; } = string.Empty;
    public string Method { get; set; } = "service-manager";
}

/// <summary>A named set of permissions a tier can start from.</summary>
public sealed record GatewaySettingsPreset(string Key, string Label, IReadOnlyList<string> Allow);

/// <summary>The whole settings file as a form.</summary>
public sealed class GatewaySettingsDraft
{
    /// <summary>The gateway's own computer: its tiers need no <c>[[machine]]</c> section.</summary>
    public string GatewayMachine { get; set; } = string.Empty;

    public List<GatewaySettingsTier> Tiers { get; set; } = [];
    public List<GatewaySettingsDatabase> Databases { get; set; } = [];
    public List<GatewaySettingsMachine> Machines { get; set; } = [];
}

/// <summary>
/// Builds the text of a gateway's <c>gateway.toml</c> from a form (#1782), for an Admin
/// to copy onto the customer's server. It only ever produces text: nothing is sent to
/// the gateway, and the gateway takes its settings from the file alone, because the file
/// is customer IT's say over what AL Workbench may do on their servers. See
/// <c>.design/on-prem-gateway.md</c>, "The settings builder, as built".
///
/// <para>The form starts from the file the gateway runs now (its effective policy
/// report), so the defaults sections of a hand-written file come back written out on each
/// tier. That is equivalent, and keeps what a tier may do in one place. The rules here
/// mirror the gateway's parser (<c>GatewayPolicyParser</c>), which this app does not
/// reference; <c>GatewaySettingsBuilderTests</c> runs that parser over what this writes so
/// the two cannot drift apart unnoticed.</para>
/// </summary>
public static partial class GatewaySettingsBuilder
{
    public const string Production = "production";
    public const string Inventory = "inventory";
    public const string Publish = "publish";
    public const string ServerSettings = "server_settings";
    public const string DefaultTenant = "default";

    /// <summary>Where the setup program puts the gateway, and so its settings file; it offers no other folder.</summary>
    public const string DefaultFilePath = @"C:\Program Files\AL Workbench Gateway\gateway.toml";

    /// <summary>
    /// How the page and its messages name a tier: the instance, with its computer when that is
    /// not the gateway's own, since two computers often run an instance of the same name.
    /// </summary>
    public static string TierName(GatewaySettingsDraft draft, GatewaySettingsTier tier)
    {
        ArgumentNullException.ThrowIfNull(draft);
        ArgumentNullException.ThrowIfNull(tier);
        var name = tier.Instance.Trim().Length > 0 ? tier.Instance.Trim() : "New service tier";
        return IsThisComputer(draft, tier.Machine) ? name : $"{name} on {tier.Machine.Trim()}";
    }

    /// <summary>The gateway's limits, as its parser has them.</summary>
    public const int MaxTiers = 200;
    public const int MaxDatabases = 100;
    public const int MaxMachines = 100;
    public const int MaxListItems = 100;
    public const int MaxTextLength = 260;

    /// <summary>The permission words in the order the file writes them.</summary>
    public static readonly IReadOnlyList<string> Permissions =
        ["inventory", "session_users", "server_settings", "publish", "unpublish", "restart", "service_control", "licence", "scripts"];

    /// <summary>
    /// Ready-made sets of permissions a tier can start from (Mads, 2026-12-17). Choosing one
    /// only ticks boxes: the file still names every permission, so a preset can never widen
    /// a file later. Session users, server settings and scripts are never in a preset:
    /// personal data, server configuration and the customer's own code are each a choice.
    /// </summary>
    public static readonly IReadOnlyList<GatewaySettingsPreset> Presets =
    [
        new("read-only", "Read-only", ["inventory"]),
        new("extensions", "Extension management", ["inventory", "publish", "unpublish", "restart", "licence"]),
        new("service-tier", "Service tier management", ["inventory", "restart", "service_control"]),
        new("full", "Full management", ["inventory", "publish", "unpublish", "restart", "service_control", "licence"]),
    ];

    /// <summary>The preset whose permissions are exactly the tier's, if any, so the form can show which one it matches.</summary>
    public static GatewaySettingsPreset? PresetOf(GatewaySettingsTier tier)
    {
        ArgumentNullException.ThrowIfNull(tier);
        return Presets.FirstOrDefault(p => tier.Allow.SetEquals(p.Allow));
    }

    /// <summary>Gives the tier exactly the preset's permissions.</summary>
    public static void Apply(GatewaySettingsTier tier, GatewaySettingsPreset preset)
    {
        ArgumentNullException.ThrowIfNull(tier);
        ArgumentNullException.ThrowIfNull(preset);
        tier.Allow = new HashSet<string>(preset.Allow, StringComparer.Ordinal);
    }

    public static readonly IReadOnlyList<string> Environments = ["production", "test", "development"];
    public static readonly IReadOnlyList<string> Scopes = ["tenant", "global"];
    public static readonly IReadOnlyList<string> PowerShells = ["5.1", "7"];
    public static readonly IReadOnlyList<string> RestartModes = ["stop-all-then-start-all", "one-by-one"];
    public static readonly IReadOnlyList<string> LicenceTargets = ["NavDatabase", "Master", "Default", "Tenant"];
    public static readonly IReadOnlyList<string> MachineMethods = ["service-manager", "powershell-remoting"];

    // [0-9], not \d: \d takes any Unicode digit, which the gateway's own reading refuses.
    [GeneratedRegex(@"^([01][0-9]|2[0-3]):[0-5][0-9]$")]
    private static partial Regex TimePattern();

    // The parser's rule: a .ps1 on a local drive, no [ or ] and no : after the drive.
    [GeneratedRegex(@"^[A-Za-z]:\\[^""<>|?*\[\]:]+\.ps1$")]
    private static partial Regex LocalScriptPath();

    /// <summary>The key a tier is known by in the form: case does not matter, as on Windows.</summary>
    public static string TierKey(string machine, string instance) =>
        $"{machine.Trim().ToLowerInvariant()}/{instance.Trim().ToLowerInvariant()}";

    /// <summary>
    /// The form for a gateway, from the file it runs now (<paramref name="report"/>) and the
    /// tiers it reported (<paramref name="inventory"/>). Without a report, every reported tier
    /// starts as read-only, as the file setup writes does.
    /// </summary>
    public static GatewaySettingsDraft FromReport(string gatewayMachine, GatewayPolicyReport? report, IReadOnlyList<GatewayInstanceRow> inventory)
    {
        ArgumentNullException.ThrowIfNull(inventory);
        var draft = new GatewaySettingsDraft { GatewayMachine = gatewayMachine };
        var reported = inventory
            .GroupBy(i => TierKey(i.Machine, i.Name))
            .ToDictionary(g => g.Key, g => g.OrderBy(i => i.MissingSince is not null).First());

        foreach (var instance in report?.Instances ?? [])
        {
            var (from, to) = SplitHours(instance.ChangeHours);
            var tier = new GatewaySettingsTier
            {
                Machine = instance.Machine,
                Instance = instance.Name,
                Environment = Environments.Contains(instance.Environment) ? instance.Environment : Production,
                Allow = new HashSet<string>(instance.Allow.Where(Permissions.Contains), StringComparer.Ordinal),
                ChangeFrom = from,
                ChangeTo = to,
                Tenants = instance.Tenants.Count == 0 ? DefaultTenant : string.Join('\n', instance.Tenants),
                Publishers = string.Join('\n', instance.Publishers ?? []),
                AllowUnsigned = instance.AllowUnsigned,
                Signers = string.Join('\n', instance.Signers ?? []),
                AllowForceSync = instance.AllowForceSync,
                ChangeSettings = string.Join('\n', instance.ChangeSettings ?? []),
                Scope = Scopes.Contains(instance.Scope) ? instance.Scope : "tenant",
                PowerShell = instance.PowerShell is { } ps && PowerShells.Contains(ps) ? ps : string.Empty,
            };
            tier.Reported = reported.GetValueOrDefault(tier.Key);
            if (draft.Tiers.All(t => t.Key != tier.Key)) draft.Tiers.Add(tier);
        }

        // A tier the gateway reported that the file no longer lists (or no file at all).
        foreach (var row in inventory.Where(i => i.MissingSince is null))
        {
            var key = TierKey(row.Machine, row.Name);
            if (draft.Tiers.Any(t => t.Key == key)) continue;
            draft.Tiers.Add(new GatewaySettingsTier
            {
                Machine = row.Machine,
                Instance = row.Name,
                Environment = Environments.Contains(row.Environment) ? row.Environment : Production,
                Reported = row,
            });
        }

        string IdOf(GatewayPolicyTier t) =>
            draft.Tiers.FirstOrDefault(x => x.Key == TierKey(t.Machine, t.Instance))?.Id ?? string.Empty;
        foreach (var database in report?.Databases ?? [])
        {
            var publishOn = IdOf(database.PublishOn);
            var restart = database.Restart.Select(IdOf).Where(id => id.Length > 0 && id != publishOn);
            draft.Databases.Add(new GatewaySettingsDatabase
            {
                Name = database.Name,
                PublishOn = publishOn,
                Restart = new HashSet<string>(restart, StringComparer.Ordinal),
                RestartMode = RestartModes.Contains(database.RestartMode) ? database.RestartMode : RestartModes[0],
                SharedRestart = database.SharedRestart,
                LicenceTarget = database.LicenceTarget is { } target && LicenceTargets.Contains(target) ? target : string.Empty,
                Before = database.Before ?? string.Empty,
                After = database.After ?? string.Empty,
            });
        }

        foreach (var machine in report?.Machines ?? [])
        {
            draft.Machines.Add(new GatewaySettingsMachine
            {
                Name = machine.Name,
                Method = MachineMethods.Contains(machine.Method) ? machine.Method : MachineMethods[0],
            });
        }
        SyncMachines(draft);
        return draft;
    }

    /// <summary>
    /// A new database section for tiers that share a database, named and grouped from what
    /// the gateway reported: every tier in the form on the same SQL Server database restarts
    /// with it, and the first that may publish publishes. Null when the tier's database was
    /// never read.
    /// </summary>
    public static GatewaySettingsDatabase? SuggestDatabase(GatewaySettingsDraft draft, GatewaySettingsTier tier)
    {
        ArgumentNullException.ThrowIfNull(draft);
        var key = DatabaseKeyOf(draft, tier);
        if (key is null || tier.Reported is not { } reported) return null;
        var members = draft.Tiers.Where(t => DatabaseKeyOf(draft, t) == key).ToList();
        var publisher = members.FirstOrDefault(t => t.Allow.Contains(Publish)) ?? tier;
        var name = $"{reported.DatabaseServer}{(string.IsNullOrEmpty(reported.DatabaseInstance) ? string.Empty : "\\" + reported.DatabaseInstance)}/{reported.DatabaseName}";
        var taken = draft.Databases.Select(d => d.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var unique = name;
        for (var n = 2; taken.Contains(unique); n++) unique = $"{name} ({n})";
        return new GatewaySettingsDatabase
        {
            Name = unique,
            PublishOn = publisher.Id,
            Restart = new HashSet<string>(members.Where(t => t != publisher).Select(t => t.Id), StringComparer.Ordinal),
        };
    }

    private static string? DatabaseKeyOf(GatewaySettingsDraft draft, GatewaySettingsTier tier) =>
        tier.Reported is { } r ? DatabaseKey.For(r.DatabaseServer, r.DatabaseInstance, r.DatabaseName, draft.GatewayMachine) : null;

    /// <summary>
    /// Keeps one <c>[[machine]]</c> entry for each other computer the tiers are on, and none
    /// for computers no tier is on any more. Call after a tier is added, removed or moved.
    /// </summary>
    public static void SyncMachines(GatewaySettingsDraft draft)
    {
        ArgumentNullException.ThrowIfNull(draft);
        var needed = draft.Tiers
            .Select(t => t.Machine.Trim())
            .Where(m => m.Length > 0 && !IsThisComputer(draft, m))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        draft.Machines.RemoveAll(m => !needed.Contains(m.Name.Trim(), StringComparer.OrdinalIgnoreCase));
        foreach (var name in needed)
        {
            if (!draft.Machines.Any(m => string.Equals(m.Name.Trim(), name, StringComparison.OrdinalIgnoreCase)))
            {
                draft.Machines.Add(new GatewaySettingsMachine { Name = name });
            }
        }
        draft.Machines.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>The names Windows uses for "this computer" mean the gateway's own, as the gateway reads them.</summary>
    public static bool IsThisComputer(GatewaySettingsDraft draft, string machine)
    {
        ArgumentNullException.ThrowIfNull(draft);
        var m = machine.Trim();
        return m.Equals(draft.GatewayMachine.Trim(), StringComparison.OrdinalIgnoreCase)
            || m.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || m is "." or "127.0.0.1" or "::1";
    }

    /// <summary>
    /// What is wrong with the form, keyed by field (<c>tiers[0].instance</c>,
    /// <c>databases[1].publishOn</c>, <c>file</c> for the whole), in the words the page
    /// shows. Empty when the file can be written. The same rules the gateway applies when
    /// it reads the file.
    /// </summary>
    public static Dictionary<string, string> Validate(GatewaySettingsDraft draft)
    {
        ArgumentNullException.ThrowIfNull(draft);
        var errors = new Dictionary<string, string>(StringComparer.Ordinal);
        void Add(string key, string message) => errors.TryAdd(key, message);

        if (draft.Tiers.Count == 0) Add("file", "Add at least one service tier.");
        if (draft.Tiers.Count > MaxTiers) Add("file", $"A gateway can manage at most {MaxTiers} service tiers.");
        if (draft.Databases.Count > MaxDatabases) Add("file", $"At most {MaxDatabases} databases are allowed.");
        if (draft.Machines.Count > MaxMachines) Add("file", $"At most {MaxMachines} other computers are allowed.");

        var keys = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < draft.Tiers.Count; i++)
        {
            var tier = draft.Tiers[i];
            var at = $"tiers[{i}]";
            if (TextProblem(tier.Machine, "The computer") is { } machine) Add($"{at}.machine", machine);
            if (TextProblem(tier.Instance, "The server instance") is { } instance) Add($"{at}.instance", instance);
            if (tier.Machine.Trim().Length > 0 && tier.Instance.Trim().Length > 0
                && !keys.Add(IsThisComputer(draft, tier.Machine) ? TierKey(draft.GatewayMachine, tier.Instance) : tier.Key))
            {
                Add($"{at}.instance", "This service tier is listed twice. Remove one.");
            }
            if (!Environments.Contains(tier.Environment)) Add($"{at}.environment", "Choose production, test or development.");
            if (tier.Allow.Any(a => !Permissions.Contains(a))) Add($"{at}.allow", "Only the listed permissions can be given.");
            if (HoursProblem(tier) is { } hours) Add($"{at}.changeHours", hours);
            if (ListProblem(tier.Tenants, "tenant", required: true) is { } tenants) Add($"{at}.tenants", tenants);
            if (ListProblem(tier.Publishers, "publisher", required: false) is { } publishers) Add($"{at}.publishers", publishers);
            if (ListProblem(tier.Signers, "signer", required: false) is { } signers) Add($"{at}.signers", signers);
            if (tier.Allow.Contains(ServerSettings) && SettingKeysProblem(tier.ChangeSettings) is { } changeSettings) Add($"{at}.changeSettings", changeSettings);
            if (!Scopes.Contains(tier.Scope)) Add($"{at}.scope", "Choose per tenant or for the whole server.");
            if (tier.PowerShell.Length > 0 && !PowerShells.Contains(tier.PowerShell)) Add($"{at}.powerShell", "Choose 5.1, 7 or let the gateway choose.");
        }

        var tierKeys = draft.Tiers.Select(t => t.Id).ToHashSet(StringComparer.Ordinal);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var owner = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < draft.Databases.Count; i++)
        {
            var database = draft.Databases[i];
            var at = $"databases[{i}]";
            if (TextProblem(database.Name, "The database name") is { } name) Add($"{at}.name", name);
            else if (!names.Add(database.Name.Trim())) Add($"{at}.name", $"\"{database.Name.Trim()}\" is used twice. Give each database its own name.");
            if (!tierKeys.Contains(database.PublishOn)) Add($"{at}.publishOn", "Choose the service tier that publishes for this database.");
            if (database.Restart.Any(k => !tierKeys.Contains(k))) Add($"{at}.restart", "A tier restarted with this database is no longer in the file. Untick it.");
            foreach (var key in database.Restart.Append(database.PublishOn).Where(tierKeys.Contains).Distinct())
            {
                if (owner.TryGetValue(key, out var other) && other != at)
                {
                    var tier = draft.Tiers.First(t => t.Id == key);
                    Add($"{at}.restart", $"{TierName(draft, tier)} is already in another database. A service tier belongs to one database.");
                }
                else
                {
                    owner[key] = at;
                }
            }
            if (!RestartModes.Contains(database.RestartMode)) Add($"{at}.restartMode", "Choose how the tiers restart.");
            if (database.LicenceTarget.Length > 0 && !LicenceTargets.Contains(database.LicenceTarget)) Add($"{at}.licenceTarget", "Choose where a licence is imported, or no licence imports.");
            if (ScriptProblem(database.Before) is { } before) Add($"{at}.before", before);
            if (ScriptProblem(database.After) is { } after) Add($"{at}.after", after);
        }

        for (var i = 0; i < draft.Machines.Count; i++)
        {
            if (!MachineMethods.Contains(draft.Machines[i].Method)) Add($"machines[{i}].method", "Choose how the gateway reaches this computer.");
        }
        return errors;
    }

    /// <summary>
    /// What the file allows that the gateway still cannot do as written: valid, so the file
    /// is shown, but worth saying before it goes on the server.
    /// </summary>
    public static List<string> Notes(GatewaySettingsDraft draft)
    {
        ArgumentNullException.ThrowIfNull(draft);
        var notes = new List<string>();
        // The gateway installs apps and imports licences only on its own computer's tiers.
        foreach (var tier in draft.Tiers.Where(t => !IsThisComputer(draft, t.Machine) && (t.Allow.Contains(Publish) || t.Allow.Contains("licence"))))
        {
            notes.Add($"{TierName(draft, tier)} may publish apps or import a licence, but the gateway does that only on tiers on {draft.GatewayMachine}. Install a gateway on {tier.Machine.Trim()} for that.");
        }
        foreach (var tier in draft.Tiers.Where(t => t.Allow.Contains("licence")))
        {
            var database = draft.Databases.FirstOrDefault(d => d.PublishOn == tier.Id || d.Restart.Contains(tier.Id));
            var name = TierName(draft, tier);
            if (database is null)
            {
                notes.Add($"{name} may import a licence, but it isn't in any database under \"Tiers that share a database\", so the gateway doesn't know where to import one. Add a database for it.");
            }
            else if (database.LicenceTarget.Length == 0)
            {
                notes.Add($"{name} may import a licence, but its database \"{database.Name.Trim()}\" has no place to import licences into. Choose one there.");
            }
            else if (database.PublishOn != tier.Id)
            {
                var publisher = draft.Tiers.FirstOrDefault(t => t.Id == database.PublishOn);
                if (publisher is not null && !publisher.Allow.Contains("licence"))
                {
                    notes.Add($"Licences for \"{database.Name.Trim()}\" are imported on {TierName(draft, publisher)}, which may not import a licence.");
                }
            }
        }
        foreach (var database in draft.Databases.Where(d => d.Before.Trim().Length > 0 || d.After.Trim().Length > 0))
        {
            var publisher = draft.Tiers.FirstOrDefault(t => t.Id == database.PublishOn);
            if (publisher is not null && !publisher.Allow.Contains("scripts"))
            {
                notes.Add($"\"{database.Name.Trim()}\" names scripts, but {TierName(draft, publisher)} may not run them, so deployments there will be refused. Tick \"Run the database's scripts\" on it, or clear the scripts.");
            }
        }
        return notes.Distinct().ToList();
    }

    /// <summary>
    /// The file's text, for a form <see cref="Validate"/> passed: plain ASCII with Windows
    /// line endings, since it is opened in Notepad. Anything that equals the gateway's own
    /// default is left out, so the file says only what was chosen.
    /// </summary>
    public static string Write(GatewaySettingsDraft draft)
    {
        ArgumentNullException.ThrowIfNull(draft);
        var text = new StringBuilder();
        void Line(string value = "") => text.Append(value).Append("\r\n");

        Line("# AL Workbench Gateway settings, built in AL Workbench.");
        Line("#");
        Line("# Replace everything in gateway.toml with this text (the file is in the gateway's");
        Line("# folder, usually C:\\Program Files\\AL Workbench Gateway). Then open a command");
        Line("# prompt with \"Run as administrator\", go to that folder and run:");
        Line("#   ALWorkbench.Gateway check");
        Line("# The gateway reads the file again by itself; no restart is needed.");
        Line("# gateway.example.toml beside the file explains every setting.");

        foreach (var tier in draft.Tiers)
        {
            Line();
            Line("[[instance]]");
            Line($"machine = {Quote(tier.Machine.Trim())}");
            Line($"name = {Quote(tier.Instance.Trim())}");
            Line($"environment = {Quote(tier.Environment)}");
            Line($"allow = {QuoteList(Permissions.Where(tier.Allow.Contains))}");
            if (tier.ChangeFrom.Trim().Length > 0) Line($"change_hours = {Quote($"{tier.ChangeFrom.Trim()}-{tier.ChangeTo.Trim()}")}");
            var tenants = Lines(tier.Tenants);
            if (!(tenants.Count == 1 && tenants[0].Equals(DefaultTenant, StringComparison.OrdinalIgnoreCase))) Line($"tenants = {QuoteList(tenants)}");
            var publishers = Lines(tier.Publishers);
            if (publishers.Count > 0) Line($"publishers = {QuoteList(publishers)}");
            if (tier.AllowUnsigned) Line("allow_unsigned = true");
            var signers = Lines(tier.Signers);
            if (signers.Count > 0) Line($"signers = {QuoteList(signers)}");
            if (tier.AllowForceSync) Line("allow_force_sync = true");
            var changeSettings = Lines(tier.ChangeSettings);
            if (tier.Allow.Contains(ServerSettings) && changeSettings.Count > 0) Line($"change_settings = {QuoteList(changeSettings)}");
            if (tier.Scope != "tenant") Line($"scope = {Quote(tier.Scope)}");
            if (tier.PowerShell.Length > 0) Line($"powershell = {Quote(tier.PowerShell)}");
        }

        foreach (var database in draft.Databases)
        {
            var publishOn = draft.Tiers.First(t => t.Id == database.PublishOn);
            // The publishing tier first, then the others in the file's order.
            var restart = draft.Tiers.Where(t => t.Id == database.PublishOn || database.Restart.Contains(t.Id))
                .OrderBy(t => t.Id != database.PublishOn)
                .ToList();
            Line();
            Line("[[database]]");
            Line($"name = {Quote(database.Name.Trim())}");
            Line($"publish_on = {TierRef(publishOn)}");
            if (restart.Count > 1)
            {
                Line("restart = [");
                foreach (var tier in restart) Line($"  {TierRef(tier)},");
                Line("]");
            }
            if (database.RestartMode != RestartModes[0]) Line($"restart_mode = {Quote(database.RestartMode)}");
            if (database.SharedRestart) Line("shared_restart = true");
            if (database.LicenceTarget.Length > 0) Line($"licence_target = {Quote(database.LicenceTarget)}");
            if (database.Before.Trim().Length > 0) Line($"before = {Path(database.Before.Trim())}");
            if (database.After.Trim().Length > 0) Line($"after = {Path(database.After.Trim())}");
        }

        foreach (var machine in draft.Machines)
        {
            Line();
            Line("[[machine]]");
            Line($"name = {Quote(machine.Name.Trim())}");
            Line($"method = {Quote(machine.Method)}");
        }
        return text.ToString();
    }

    /// <summary>The non-empty lines of a list typed one per line, trimmed, each once (ignoring case).</summary>
    public static List<string> Lines(string text) =>
        text.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    private static (string From, string To) SplitHours(string? hours)
    {
        if (string.IsNullOrWhiteSpace(hours)) return (string.Empty, string.Empty);
        var dash = hours.IndexOf('-', StringComparison.Ordinal);
        return dash < 0 ? (hours, string.Empty) : (hours[..dash].Trim(), hours[(dash + 1)..].Trim());
    }

    private static string? HoursProblem(GatewaySettingsTier tier)
    {
        var from = tier.ChangeFrom.Trim();
        var to = tier.ChangeTo.Trim();
        if (from.Length == 0 && to.Length == 0) return null;
        if (from.Length == 0 || to.Length == 0) return "Give both times, or neither for any time.";
        if (!TimePattern().IsMatch(from) || !TimePattern().IsMatch(to)) return "Give a start and an end time.";
        if (from == to) return "The hours start and end at the same time. Clear both for any time.";
        return null;
    }

    private static string? TextProblem(string value, string what)
    {
        var text = value.Trim();
        if (text.Length == 0) return $"{what} is required.";
        if (text.Length > MaxTextLength) return $"{what} is longer than {MaxTextLength} characters.";
        if (text.Any(char.IsControl)) return $"{what} contains a tab or a line break.";
        return null;
    }

    private static string? ListProblem(string value, string what, bool required)
    {
        var lines = Lines(value);
        if (lines.Count == 0) return required ? $"Give at least one {what}." : null;
        if (lines.Count > MaxListItems) return $"At most {MaxListItems} entries.";
        if (lines.Any(l => l.Length > MaxTextLength)) return $"A {what} is longer than {MaxTextLength} characters.";
        if (lines.Any(l => l.Any(char.IsControl))) return $"A {what} contains a tab.";
        return null;
    }

    /// <summary>The gateway's own rules for <c>change_settings</c>: a setting's name, never one holding a secret.</summary>
    private static string? SettingKeysProblem(string value)
    {
        if (ListProblem(value, "setting", required: false) is { } problem) return problem;
        foreach (var key in Lines(value))
        {
            if (key.Length > GatewayServerSettingParameters.MaxKeyChars || !key.All(char.IsAsciiLetterOrDigit) || !char.IsAsciiLetter(key[0]))
            {
                return $"\"{key}\" is not a setting's name. Write it as Business Central spells it, for example SqlCommandTimeout.";
            }
            if (GatewayServerSettingSecrets.IsSecret(key)) return $"{key} holds a secret, and AL Workbench never changes secrets.";
        }
        return null;
    }

    private static string? ScriptProblem(string value)
    {
        var path = value.Trim();
        if (path.Length == 0) return null;
        if (path.Length > MaxTextLength || path.Any(char.IsControl)) return $"The path is longer than {MaxTextLength} characters or contains a tab.";
        if (path.IndexOfAny(['[', ']']) >= 0) return "The path must not contain [ or ]. Rename the script or its folder.";
        if (!LocalScriptPath().IsMatch(path) || path.Contains(@"\..\", StringComparison.Ordinal))
        {
            return @"Give the full path of a .ps1 file on the gateway's computer, for example C:\ALWorkbench\before-deploy.ps1.";
        }
        return null;
    }

    private static string TierRef(GatewaySettingsTier tier) =>
        $"{{ machine = {Quote(tier.Machine.Trim())}, instance = {Quote(tier.Instance.Trim())} }}";

    private static string QuoteList(IEnumerable<string> values) => "[" + string.Join(", ", values.Select(Quote)) + "]";

    /// <summary>A Windows path as a TOML literal string, so its backslashes read as typed; a basic string when it holds a quote.</summary>
    private static string Path(string path) =>
        path.Contains('\'', StringComparison.Ordinal) || path.Any(c => c < 0x20 || c > 0x7E) ? Quote(path) : $"'{path}'";

    /// <summary>A TOML basic string. Anything outside printable ASCII is escaped, so the file stays ASCII.</summary>
    private static string Quote(string value)
    {
        var quoted = new StringBuilder("\"");
        // By scalar value, not UTF-16 unit: TOML refuses an escaped half of a surrogate pair.
        foreach (var rune in value.EnumerateRunes())
        {
            quoted.Append(rune.Value switch
            {
                '"' => "\\\"",
                '\\' => "\\\\",
                < 0x20 or (> 0x7E and <= 0xFFFF) => string.Create(CultureInfo.InvariantCulture, $"\\u{rune.Value:X4}"),
                > 0xFFFF => string.Create(CultureInfo.InvariantCulture, $"\\U{rune.Value:X8}"),
                _ => rune.ToString(),
            });
        }
        return quoted.Append('"').ToString();
    }
}
