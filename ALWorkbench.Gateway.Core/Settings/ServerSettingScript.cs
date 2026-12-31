using System.Text.Json.Nodes;
using ALWorkbench.Gateway.Contracts;
using ALWorkbench.Gateway.Core.PowerShell;

namespace ALWorkbench.Gateway.Core.Settings;

/// <summary>
/// The fixed piece of PowerShell <c>change-server-setting</c> runs (#1796): read the key's
/// value with <c>Get-NAVServerConfiguration</c>, stop when it is not the value AL Workbench
/// showed, otherwise write the new one with <c>Set-NAVServerConfiguration</c> to the tier's
/// configuration file and read it back. Like the other scripts it is a constant; the command
/// reaches it only as data in <c>$Parameters</c>. Written to the file only
/// (<c>-ApplyTo ConfigFile</c>, where the cmdlet has the parameter): a running tier picks the
/// value up when it restarts, which the command asks for separately. See
/// <c>.design/on-prem-gateway.md</c>, "Changing server settings, as built".
/// </summary>
public static class ServerSettingScript
{
    /// <summary>Reading and writing one line of the configuration file; two minutes is far beyond it.</summary>
    public static readonly TimeSpan Timeout = TimeSpan.FromMinutes(2);

    /// <summary>The parameters of <see cref="Change"/>.</summary>
    public static JsonObject Parameters(string instance, string key, string expected, string value) => new()
    {
        [GatewayCommandParameters.Instance] = instance,
        [GatewayServerSettingParameters.KeyParameter] = key,
        [GatewayServerSettingParameters.ExpectedParameter] = expected,
        [GatewayServerSettingParameters.ValueParameter] = value,
    };

    /// <summary>Returns one object: <c>{ ok, found, conflict, before, after, error }</c>.</summary>
    public static readonly PowerShellOperation Change = new("change-server-setting", """
        $instance = [string]$Parameters.instance
        $key = [string]$Parameters.key
        $expected = [string]$Parameters.expected
        $value = [string]$Parameters.value

        function Get-Reason($record) {
            $e = $record.Exception
            while ($null -ne $e.InnerException) { $e = $e.InnerException }
            $text = ([string]$e.Message).Trim()
            if ($text.Length -gt 900) { $text = $text.Substring(0, 900) + '...' }
            if ($text.Length -eq 0) { $text = 'It failed without saying why.' }
            return $text
        }

        # As the inventory reads them: from the XML where this version has -AsXml, else the
        # list. The last entry wins, as in the inventory. The key must be spelled as the tier
        # spells it, so the secret check on the gateway's side judges the real name.
        $asXml = $false
        function Read-Entries {
            if ($asXml) {
                @((Get-NAVServerConfiguration -ServerInstance $instance -AsXml -ErrorAction Stop).configuration.appSettings.add)
            } else {
                @(Get-NAVServerConfiguration -ServerInstance $instance -ErrorAction Stop)
            }
        }
        function Read-Setting {
            $found = $null
            foreach ($entry in Read-Entries) {
                if ($null -ne $entry -and [string]$entry.key -ceq $key) { $found = [string]$entry.value }
            }
            return $found
        }

        $result = [ordered]@{ ok = $false; found = $false; conflict = $false; before = $null; after = $null; error = $null }
        try {
            foreach ($name in @('Get-NAVServerConfiguration', 'Set-NAVServerConfiguration')) {
                if ($null -eq (Get-Command -Name $name -ErrorAction SilentlyContinue)) {
                    throw ('This Business Central version has no ' + $name + ', so the gateway cannot change server settings on it.')
                }
            }
            $asXml = (Get-Command -Name 'Get-NAVServerConfiguration').Parameters.ContainsKey('AsXml')
            $before = Read-Setting
            if ($null -eq $before) {
                $other = @(Read-Entries | Where-Object { $null -ne $_ -and [string]$_.key -eq $key } | Select-Object -Last 1)
                if ($other.Count -gt 0) { throw ('The service tier spells this setting ' + [string]$other[0].key + ', not ' + $key + '.') }
                throw ('The service tier has no setting called ' + $key + '.')
            }
            $result.found = $true
            $result.before = $before
            # Trimmed, as the inventory trims what AL Workbench was shown.
            if ($before.Trim() -cne $expected) {
                $result.conflict = $true
            } else {
                $set = Get-Command -Name 'Set-NAVServerConfiguration'
                $arguments = @{ ServerInstance = $instance; KeyName = $key; KeyValue = $value }
                if ($set.Parameters.ContainsKey('ApplyTo')) { $arguments['ApplyTo'] = 'ConfigFile' }
                Write-GatewayLog ('Set-NAVServerConfiguration, setting ' + $key + '.')
                Set-NAVServerConfiguration @arguments -ErrorAction Stop | Out-Null
                # Written: from here a failure to read it back does not undo that.
                $result.ok = $true
                try { $result.after = Read-Setting } catch { $result.error = 'Changed, but reading it back failed: ' + (Get-Reason $_) }
            }
        } catch {
            $result.error = Get-Reason $_
        }
        [pscustomobject]$result
        """);
}
