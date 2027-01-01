using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security.Principal;
using System.Text;
using System.Text.Json.Nodes;
using ALWorkbench.Gateway;
using ALWorkbench.Gateway.Contracts;
using ALWorkbench.Gateway.Core;
using ALWorkbench.Gateway.Core.Inventory;
using ALWorkbench.Gateway.Core.Policy;
using ALWorkbench.Gateway.Core.PowerShell;
using ALWorkbench.Gateway.Core.RestartGroup;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Hosting.WindowsServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging.EventLog;

// The program customer IT runs. Six commands:
//   register --url <address> --code <code>   make a key, exchange the code, print the fingerprint
//   install [--account DOMAIN\name$]           create the Windows service (see ServiceInstaller)
//   uninstall                                  remove the service, the key and the stored settings
//   init                                       write a starter gateway.toml listing this computer's tiers (setup runs it)
//   check [--inventory <folder>]               read gateway.toml and try each local tier, changing nothing;
//                                              with --inventory, also save what the inventory reads from each
//   run                                        the service itself; Windows starts it with this, and from an
//                                              administrator's command prompt it runs in that window (trial package)
// See .design/on-prem-gateway.md.

if (!OperatingSystem.IsWindows())
{
    Console.Error.WriteLine("The AL Workbench Gateway runs on Windows only.");
    return 1;
}
return await GatewayProgram.MainAsync(args);

[SupportedOSPlatform("windows")]
internal static class GatewayProgram
{
    /// <summary><c>%ProgramData%\AL Workbench Gateway</c>.</summary>
    private static readonly GatewayDataFolder Folder = new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), ServiceInstaller.DisplayName));

    public static async Task<int> MainAsync(string[] args)
    {
        if (WindowsServiceHelpers.IsWindowsService()) return await RunAsync(args);

        Console.OutputEncoding = Encoding.UTF8;
        var command = args.FirstOrDefault()?.ToLowerInvariant();
        try
        {
            return command switch
            {
                "register" => await RegisterAsync(Options(args)),
                "install" => Install(Options(args)),
                "uninstall" => Uninstall(),
                "check" => await CheckAsync(Options(args)),
                "init" => Init(),
                "run" => await RunAsync(args),
                _ => Usage(command),
            };
        }
        catch (UsageException ex)
        {
            Console.Error.WriteLine(ex.Message);
            return 2;
        }
        catch (DataFolderAccessException ex)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
        catch (LocalAdministratorsException ex)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
    }

    private static int Usage(string? command)
    {
        if (command is not null and not ("help" or "--help" or "-h" or "/?"))
        {
            Console.Error.WriteLine($"'{command}' is not a command of the AL Workbench Gateway.");
            Console.Error.WriteLine();
        }
        Console.WriteLine("""
            AL Workbench Gateway

            Usage, from a command prompt opened with "Run as administrator":

              ALWorkbench.Gateway install [--account DOMAIN\name$]
                  Creates the Windows service "AL Workbench Gateway". It runs as its own
                  account (NT SERVICE\ALWorkbenchGateway) unless you name a group managed
                  service account, and adds that account to the local Administrators
                  group, which Business Central's administration cmdlets require. Run on
                  an installed gateway, it only makes sure of that group.

              ALWorkbench.Gateway register --url <AL Workbench address> --code <registration code>
                  Connects this computer to AL Workbench. An Admin gets the code in
                  AL Workbench under Administration → Gateways → Add gateway, and then
                  approves the gateway there.

              ALWorkbench.Gateway init
                  Writes a gateway.toml beside the program that lists the Business
                  Central service tiers on this computer, allowed only to be reported on.
                  Does nothing if gateway.toml already exists. Setup runs this for you.

              ALWorkbench.Gateway check [--inventory <folder>]
                  Reads gateway.toml beside the program, shows what it allows for each
                  service tier, checks that only administrators can change it, and asks
                  each service tier on this computer for its state. Changes nothing.
                  With --inventory, also reads each service tier on this computer the
                  way the gateway reports it to AL Workbench (versions, tenants, apps,
                  sessions, licence) and saves it as one file per tier in <folder>.

              ALWorkbench.Gateway run
                  Runs the gateway in this window instead of as a service, for trying it
                  out. Register first. Ctrl+C stops it.

              ALWorkbench.Gateway uninstall
                  Removes the service, takes its account out of the local Administrators
                  group, and deletes the gateway's key and its settings. The log files stay.

            Log: Windows event log (Application, source "AL Workbench Gateway") and the
            daily files in %ProgramData%\AL Workbench Gateway\logs.
            """);
        return command is null or "help" or "--help" or "-h" or "/?" ? 0 : 2;
    }

    private static async Task<int> RegisterAsync(Dictionary<string, string> options)
    {
        RequireAdministrator();
        var settingsStore = new JsonFileGatewaySettingsStore(Folder.SettingsFile);
        var account = settingsStore.Load()?.ServiceAccount ?? ServiceInstaller.VirtualAccount;
        DataFolderAccess.Apply(Folder, account);

        using var logs = new RollingFileLoggerProvider(Folder.LogFolder, SystemGatewayClock.Instance);
        var logger = logs.CreateLogger("ALWorkbench.Gateway.Register");
        var keys = new CngSigningKeyStore();
        using var http = GatewayHttp.Create();
        var registration = new GatewayRegistration(http, keys, settingsStore, SystemGatewayClock.Instance, logger);
        if (settingsStore.Load() is not { ServiceAccount: not null })
        {
            // Registering before installing: the key goes to the account install will use by default.
            settingsStore.Save((settingsStore.Load() ?? new GatewaySettings()) with { ServiceAccount = account });
        }

        Console.WriteLine("Registering this computer with AL Workbench...");
        GatewaySettings settings;
        try
        {
            settings = await registration.RegisterAsync(
                Option(options, "url"), Option(options, "code"), Environment.MachineName, GatewayHttp.ProgramVersion, CancellationToken.None);
        }
        catch (GatewayRegistrationException ex)
        {
            Console.Error.WriteLine();
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
        // Again, now the settings file and the first log file exist: they are owned by
        // Administrators and inherit the folder's rights like everything else in it.
        DataFolderAccess.Apply(Folder, settings.ServiceAccount ?? account);

        Console.WriteLine($"""

            Registered with {settings.WorkbenchUrl}.
              Gateway name:     {settings.Name}
              Key fingerprint:  {settings.KeyFingerprint}
              Key kept in:      {keys.LastCreatedIn}

            An Admin must now approve this gateway in AL Workbench, under
            Administration → Gateways. Before approving, they should check that the
            fingerprint shown there is {settings.KeyFingerprint}. If it is not, do not approve it.
            """);
        if (keys.PlatformFallbackReason is not null)
        {
            Console.WriteLine($"The key is not in a TPM because the TPM could not be used: {keys.PlatformFallbackReason}");
        }

        if (ServiceInstaller.IsInstalled())
        {
            Console.WriteLine("Restarting the AL Workbench Gateway service so it uses the new key...");
            ServiceInstaller.Stop();
            ServiceInstaller.Start();
            Console.WriteLine("Done. The service is running and will take commands once the gateway is approved.");
        }
        else
        {
            Console.WriteLine("Next, run: ALWorkbench.Gateway install");
            Console.WriteLine("To try it in this window first, run: ALWorkbench.Gateway run");
        }
        return 0;
    }

    private static int Install(Dictionary<string, string> options)
    {
        RequireAdministrator();
        var account = options.GetValueOrDefault("account")?.Trim();
        if (string.IsNullOrEmpty(account))
        {
            account = ServiceInstaller.VirtualAccount;
        }
        else if (!account.EndsWith('$'))
        {
            throw new UsageException(
                $"'{account}' is not a group managed service account (their names end in $). The gateway never stores a password, " +
                "so it runs either as its own account (leave out --account) or as a group managed service account.");
        }
        if (ServiceInstaller.IsInstalled())
        {
            // Installed already (an upgrade by setup, or install run twice): only make
            // sure the account it runs as can use Business Central's cmdlets, which a
            // gateway installed before that was required may not. The account is the one
            // the service really runs as, whatever install recorded.
            var store = new JsonFileGatewaySettingsStore(Folder.SettingsFile);
            var installedAs = ServiceInstaller.LogonAccount() ?? store.Load()?.ServiceAccount ?? ServiceInstaller.VirtualAccount;
            if (options.ContainsKey("account") && !string.Equals(account, installedAs, StringComparison.OrdinalIgnoreCase))
            {
                Console.Error.WriteLine($"The AL Workbench Gateway service is already installed, running as {installedAs}. Run 'ALWorkbench.Gateway uninstall' first to install it as {account}.");
                return 1;
            }
            if (!LocalAdministrators.Add(installedAs))
            {
                Console.WriteLine($"The AL Workbench Gateway service is already installed, running as {installedAs}, which is in the local {LocalAdministrators.GroupName} group. Nothing to do.");
                return 0;
            }
            if (store.Load() is { } recorded)
            {
                store.Save(recorded with { AddedToAdministrators = true });
                DataFolderAccess.Apply(Folder, installedAs);
            }
            Console.WriteLine($"The AL Workbench Gateway service is already installed. Added {installedAs} to the local {LocalAdministrators.GroupName} group, which Business Central's administration cmdlets require.");
            if (ServiceInstaller.IsRunning())
            {
                // Windows gives a process its groups when it starts.
                ServiceInstaller.Stop(GatewayProgram.ShutdownTimeout);
                ServiceInstaller.Start();
                Console.WriteLine("Restarted the service so the change takes effect.");
            }
            return 0;
        }
        var executable = Environment.ProcessPath ?? throw new InvalidOperationException("Cannot tell where this program is.");

        // The rights go on before anything is read from or written to the folder, and
        // again after, so the settings file is covered too.
        DataFolderAccess.Apply(Folder, account);
        var settingsStore = new JsonFileGatewaySettingsStore(Folder.SettingsFile);
        var settings = (settingsStore.Load() ?? new GatewaySettings()) with { ServiceAccount = account };
        settingsStore.Save(settings);
        DataFolderAccess.Apply(Folder, account);
        if (!EventLog.SourceExists(ServiceInstaller.DisplayName))
        {
            EventLog.CreateEventSource(new EventSourceCreationData(ServiceInstaller.DisplayName, "Application"));
        }
        var keys = new CngSigningKeyStore();
        if (settings.KeyName.Length > 0 && keys.Exists(settings.KeyName))
        {
            keys.GrantAccess(settings.KeyName, account);
        }

        ServiceInstaller.Create(executable, account);
        Console.WriteLine($"Installed the service \"{ServiceInstaller.DisplayName}\", running as {account}.");
        // After the service exists: only then does a virtual account have a SID.
        try
        {
            var added = LocalAdministrators.Add(account);
            settings = settings with { AddedToAdministrators = added };
            settingsStore.Save(settings);
            DataFolderAccess.Apply(Folder, account);
            Console.WriteLine(added
                ? $"Added {account} to the local {LocalAdministrators.GroupName} group, which Business Central's administration cmdlets require."
                : $"{account} is already in the local {LocalAdministrators.GroupName} group, which Business Central's administration cmdlets require.");
        }
        catch (LocalAdministratorsException ex)
        {
            // The service exists; running install again only retries this step.
            Console.Error.WriteLine(ex.Message);
            Console.Error.WriteLine($"The service was installed, but without that group Business Central refuses the gateway. Fix the cause and run 'ALWorkbench.Gateway install' again{(settings.GatewayId != 0 ? ", then start the service" : string.Empty)}.");
            return 1;
        }
        if (settings.GatewayId != 0)
        {
            ServiceInstaller.Start();
            Console.WriteLine("Started it. It takes commands once an Admin has approved the gateway in AL Workbench.");
        }
        else
        {
            Console.WriteLine("Next, register it: ALWorkbench.Gateway register --url <AL Workbench address> --code <registration code>");
        }
        return 0;
    }

    /// <summary>
    /// Writes the starter <c>gateway.toml</c> (#1778): this computer's service tiers,
    /// inventory only. Never replaces an existing file, which is customer IT's. The file
    /// lands in the program folder and inherits its rights, which only administrators
    /// can change.
    /// </summary>
    private static int Init()
    {
        RequireAdministrator();
        var options = GatewayWorker.PolicyOptions();
        if (File.Exists(options.PolicyFile))
        {
            Console.WriteLine($"{options.PolicyFile} already exists, so it was left as it is.");
            return 0;
        }
        const string prefix = "MicrosoftDynamicsNavServer$";
        var tiers = System.ServiceProcess.ServiceController.GetServices()
            .Select(s => s.ServiceName)
            .Where(n => n.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && n.Length > prefix.Length)
            .Select(n => n[prefix.Length..])
            .ToList();
        File.WriteAllText(options.PolicyFile, StarterPolicy.Create(Environment.MachineName, tiers), new UTF8Encoding(false));
        Console.WriteLine(tiers.Count == 0
            ? $"Wrote {options.PolicyFile}. No Business Central service tiers were found on this computer; add them as gateway.example.toml shows."
            : $"Wrote {options.PolicyFile} with {tiers.Count} service tier(s), allowed only to be reported on: {string.Join(", ", tiers.Order(StringComparer.OrdinalIgnoreCase))}.");
        return 0;
    }

    private static int Uninstall()
    {
        RequireAdministrator();
        if (ServiceInstaller.IsInstalled())
        {
            // Before deleting the service, while a virtual account still resolves. Only a
            // membership the gateway added: a virtual account's is always ours (the
            // account exists only for this service); a group managed service account may
            // have been an administrator for other reasons before.
            var recorded = new JsonFileGatewaySettingsStore(Folder.SettingsFile).Load();
            var account = ServiceInstaller.LogonAccount() ?? recorded?.ServiceAccount ?? ServiceInstaller.VirtualAccount;
            if (recorded?.AddedToAdministrators == true || string.Equals(account, ServiceInstaller.VirtualAccount, StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    LocalAdministrators.Remove(account);
                    Console.WriteLine($"Removed {account} from the local {LocalAdministrators.GroupName} group.");
                }
                catch (LocalAdministratorsException ex)
                {
                    Console.Error.WriteLine(ex.Message);
                }
            }
            ServiceInstaller.Delete();
            Console.WriteLine("Removed the AL Workbench Gateway service.");
        }

        var settingsStore = new JsonFileGatewaySettingsStore(Folder.SettingsFile);
        var settings = settingsStore.Load();
        var keys = new CngSigningKeyStore();
        if (settings is { KeyName.Length: > 0 })
        {
            keys.Delete(settings.KeyName);
            Console.WriteLine("Deleted the gateway's key from the Windows key store.");
        }
        settingsStore.Delete();
        foreach (var folder in new[] { Folder.StateFolder, Folder.WorkFolder })
        {
            if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
        }
        if (EventLog.SourceExists(ServiceInstaller.DisplayName)) EventLog.DeleteEventSource(ServiceInstaller.DisplayName);
        Console.WriteLine($"Deleted the gateway's settings. The log files are kept in {Folder.LogFolder}; delete them when you no longer need them.");
        if (settings is { GatewayId: > 0 })
        {
            Console.WriteLine($"Ask an Admin to revoke gateway '{settings.Name}' in AL Workbench under Administration → Gateways.");
        }
        return 0;
    }

    /// <summary>
    /// What customer IT runs after editing gateway.toml: the file's mistakes, who else
    /// can change it, what each tier is allowed, and a harmless read from each tier on
    /// this computer, which proves the right PowerShell and administration module load.
    /// </summary>
    private static async Task<int> CheckAsync(Dictionary<string, string> arguments)
    {
        RequireAdministrator();
        var inventoryFolder = arguments.GetValueOrDefault("inventory");
        if (arguments.Keys.Any(k => !string.Equals(k, "inventory", StringComparison.OrdinalIgnoreCase)))
        {
            throw new UsageException("check takes one option: --inventory <folder>.");
        }
        var options = GatewayWorker.PolicyOptions();
        var source = new GatewayPolicySource(options, new WindowsFileAccessCheck(), SystemGatewayClock.Instance, LocalTimeZone.Read, NullLogger.Instance);
        source.Refresh();
        var report = source.FullReport;

        Console.WriteLine($"Settings file: {options.PolicyFile}");
        Console.WriteLine(report.State switch
        {
            GatewayPolicyStates.Valid => "The settings are correct.",
            GatewayPolicyStates.Invalid => "The settings have mistakes. Until they are corrected, the gateway only reads from the tiers the last correct version listed:",
            GatewayPolicyStates.Missing => "There is no gateway.toml yet. Copy gateway.example.toml to gateway.toml and list your service tiers in it.",
            _ => "Someone other than administrators can change the gateway's files, so the gateway will not run:",
        });
        foreach (var problem in report.Problems) Console.WriteLine("  - " + problem);
        Console.WriteLine(source.InForce.ReportMetrics
            ? "Readings of this computer (processor, memory, disk space) are sent to AL Workbench. Set report_metrics = false under [gateway] to stop them."
            : "Readings of this computer are not sent ([gateway] report_metrics = false).");
        Console.WriteLine();

        // This check runs as you, an administrator, so its reads below succeed even when
        // the service's own would be refused: say whether the service account is one too.
        var failed = report.State != GatewayPolicyStates.Valid;
        if (ServiceInstaller.IsInstalled())
        {
            var serviceAccount = ServiceInstaller.LogonAccount() ?? ServiceInstaller.VirtualAccount;
            switch (LocalAdministrators.IsMember(serviceAccount))
            {
                case true:
                    Console.WriteLine($"Service account: {serviceAccount}, a member of the local {LocalAdministrators.GroupName} group.");
                    break;
                case false when string.Equals(serviceAccount, ServiceInstaller.VirtualAccount, StringComparison.OrdinalIgnoreCase):
                    Console.WriteLine($"Service account: {serviceAccount} is not a member of the local {LocalAdministrators.GroupName} group, so Business Central's");
                    Console.WriteLine("  administration cmdlets refuse it and the gateway cannot read or change any service tier.");
                    Console.WriteLine("  Run 'ALWorkbench.Gateway install' again to add it.");
                    failed = true;
                    break;
                case false:
                    // A domain account can be an administrator through a group nested in this one.
                    Console.WriteLine($"Service account: {serviceAccount} is not itself a member of the local {LocalAdministrators.GroupName} group. Unless it is");
                    Console.WriteLine("  one through a domain group, Business Central's administration cmdlets refuse it; 'ALWorkbench.Gateway install' adds it.");
                    break;
                default:
                    Console.WriteLine($"Service account: Windows does not know {serviceAccount}.");
                    failed = true;
                    break;
            }
            Console.WriteLine();
        }

        var locator = new RegistryServiceTierLocator();
        var runner = new PowerShellRunner(new SystemProcessRunner(new JobObjectContainment()), PowerShellExecutables.Windows(), new WindowsFileAccessCheck());
        foreach (var instance in source.InForce.Instances.Where(i =>
                     string.Equals(i.Tier.Machine, Environment.MachineName, StringComparison.OrdinalIgnoreCase)))
        {
            Console.WriteLine();
            Console.Write($"Asking {instance.Tier} for its state... ");
            var install = locator.Find(instance.Tier.Instance);
            if (install is null)
            {
                Console.WriteLine($"there is no Business Central service for {instance.Tier.Instance} on this computer.");
                failed = true;
                continue;
            }
            var target = new PowerShellTarget(PowerShellChoice.For(instance.PowerShell, install.Version), install.ServiceFolder);
            var result = await runner.RunAsync(PowerShellOperations.SelfTest, target,
                new JsonObject { [GatewayCommandParameters.Instance] = instance.Tier.Instance }, TimeSpan.FromMinutes(2), null, CancellationToken.None);
            if (result.Succeeded)
            {
                Console.WriteLine($"{result.Output.FirstOrDefault()?["state"]}, version {result.Output.FirstOrDefault()?["version"]} (PowerShell {result.Output.FirstOrDefault()?["powerShell"]}).");
            }
            else
            {
                Console.WriteLine("failed.");
                Console.WriteLine("  " + result.Error);
                failed = true;
            }
        }

        if (inventoryFolder is not null && !await SaveInventoryAsync(source.InForce, inventoryFolder, runner, locator)) failed = true;
        return failed ? 1 : 0;
    }

    /// <summary>
    /// Runs the inventory script against each tier on this computer that allows
    /// <c>inventory</c>, and saves what it printed, untouched, as one JSON file per tier:
    /// the real-world samples AL Workbench's tests are meant to read (see
    /// ALDevToolbox.Tests/Gateways/InventorySamples). Changes nothing on the tiers.
    /// </summary>
    private static async Task<bool> SaveInventoryAsync(GatewayPolicy policy, string folder, PowerShellRunner runner, IServiceTierLocator locator)
    {
        Directory.CreateDirectory(folder);
        var reader = new PowerShellInventoryReader(runner, locator, Environment.MachineName);
        var ok = true;
        Console.WriteLine();
        Console.WriteLine($"Saving what the inventory reads to {folder}. The files hold each tier's app list and licence information:");
        Console.WriteLine("share them only with whoever looks after AL Workbench.");
        foreach (var instance in policy.Instances.Where(i =>
                     i.Allows(PolicyPermission.Inventory)
                     && string.Equals(i.Tier.Machine, Environment.MachineName, StringComparison.OrdinalIgnoreCase)))
        {
            Console.Write($"Reading {instance.Tier}... ");
            var raw = await reader.ReadRawAsync(instance, null, CancellationToken.None);
            if (raw.Output is null)
            {
                Console.WriteLine("failed.");
                Console.WriteLine("  " + raw.Error);
                ok = false;
                continue;
            }
            var file = Path.Combine(folder, $"inventory-{GatewayRunner.SafeFileName(instance.Tier.Machine)}-{GatewayRunner.SafeFileName(instance.Tier.Instance)}.json");
            await File.WriteAllTextAsync(file, raw.Output.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
            var unavailable = raw.Output["unavailable"] is JsonObject reasons ? reasons.Count : 0;
            Console.WriteLine($"saved {Path.GetFileName(file)} (PowerShell {raw.PowerShell}; {unavailable} part(s) could not be read).");
        }
        return ok;
    }

    /// <summary>
    /// How long stopping may take: one service tier's start (a restart group the stop
    /// caught with tiers down starts them before the verb returns, #1368), then the
    /// result grace, plus room for the rest. A stop with nothing running takes seconds.
    /// </summary>
    internal static readonly TimeSpan ShutdownTimeout = RestartTimeouts.Default.Start + ServiceControlScript.ProcessMargin
        + GatewayRunnerOptions.DefaultResultGrace + TimeSpan.FromSeconds(15);

    private static async Task<int> RunAsync(string[] args)
    {
        var builder = Host.CreateApplicationBuilder(args);
        builder.Services.AddWindowsService(options => options.ServiceName = ServiceInstaller.ServiceName);
        if (WindowsServiceHelpers.IsWindowsService())
        {
            // Replaces the lifetime AddWindowsService registered, to ask Windows for the
            // time below when it stops the service.
            builder.Services.AddSingleton<IHostLifetime, GatewayServiceLifetime>();
        }
        // Room for tiers stopped by a restart group to be started again, and for a
        // finished command's result to reach AL Workbench while stopping
        // (GatewayRunnerOptions.ResultGrace). Anything that runs out of time is put right
        // on the next start (StoppedTierRecovery, the saved result).
        builder.Services.Configure<HostOptions>(options => options.ShutdownTimeout = ShutdownTimeout);
        builder.Services.AddSingleton(Folder);
        builder.Services.AddHostedService<GatewayWorker>();

        builder.Logging.ClearProviders();
        builder.Logging.AddFilter("Microsoft", LogLevel.Warning);
        builder.Logging.AddProvider(new RollingFileLoggerProvider(Folder.LogFolder, SystemGatewayClock.Instance));
        if (WindowsServiceHelpers.IsWindowsService())
        {
            builder.Logging.AddEventLog(settings =>
            {
                settings.SourceName = ServiceInstaller.DisplayName;
                settings.LogName = "Application";
            });
            // The event log provider only takes warnings unless told otherwise; customer
            // IT wants every command there, which is logged as information.
            builder.Logging.AddFilter<EventLogLoggerProvider>("ALWorkbench", LogLevel.Information);
        }
        else
        {
            builder.Logging.AddSimpleConsole(o => o.SingleLine = true);
        }

        await builder.Build().RunAsync();
        // GatewayWorker sets 1 when the gateway stopped on an error, so Windows'
        // recovery options restart it.
        return Environment.ExitCode;
    }

    private static void RequireAdministrator()
    {
        using var identity = WindowsIdentity.GetCurrent();
        if (!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
        {
            throw new UsageException("Run this from a command prompt opened with \"Run as administrator\".");
        }
    }

    private static Dictionary<string, string> Options(string[] args)
    {
        var options = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 1; i < args.Length; i++)
        {
            if (!args[i].StartsWith("--", StringComparison.Ordinal))
            {
                throw new UsageException($"'{args[i]}' is not an option. Options start with --, for example --url.");
            }
            if (i + 1 >= args.Length) throw new UsageException($"{args[i]} needs a value after it.");
            options[args[i][2..]] = args[++i];
        }
        return options;
    }

    private static string? Option(Dictionary<string, string> options, string name) => options.GetValueOrDefault(name);

    private sealed class UsageException : Exception
    {
        public UsageException(string message) : base(message) { }
    }
}
