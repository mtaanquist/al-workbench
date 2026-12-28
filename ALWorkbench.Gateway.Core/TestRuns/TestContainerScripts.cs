namespace ALWorkbench.Gateway.Core.TestRuns;

/// <summary>
/// The two PowerShell scripts a test run runs inside its container with <c>docker exec</c>.
/// Both are fixed text written by the gateway into the folder it shares with the container;
/// what they act on comes from a JSON file beside them, never from the script text, so
/// nothing in a command can become script. Each prints one line starting with
/// <see cref="ResultMarker"/> followed by JSON, which <see cref="TestContainerOutput"/> reads.
/// </summary>
public static class TestContainerScripts
{
    /// <summary>Starts the line that carries a script's result.</summary>
    public const string ResultMarker = "AWB-RESULT:";

    public const string InspectFile = "awb-inspect.ps1";

    public const string PublishFile = "awb-publish.ps1";

    /// <summary>The JSON <see cref="Publish"/> reads: the apps to publish, in order.</summary>
    public const string PublishListFile = "awb-publish.json";

    /// <summary>The folder the gateway shares with the container, as the container sees it.</summary>
    public const string SharedFolder = @"C:\run\my";

    /// <summary>
    /// Loads Business Central's administration cmdlets from the container's own service
    /// folder, as the gateway does on a real tier (<c>PowerShellRunner</c>).
    /// </summary>
    private const string LoadModule = """
        $ErrorActionPreference = 'Stop'
        $ProgressPreference = 'SilentlyContinue'
        $folder = Get-ChildItem -Path 'C:\Program Files\Microsoft Dynamics NAV\*\Service', 'C:\Program Files\Microsoft Dynamics 365 Business Central\*\Service' -Directory -ErrorAction SilentlyContinue |
            Sort-Object -Property FullName -Descending | Select-Object -First 1
        if ($null -eq $folder) { throw 'The container has no Business Central service folder.' }
        $tool = Join-Path $folder.FullName 'NavAdminTool.ps1'
        if (Test-Path -LiteralPath $tool -PathType Leaf) {
            . $tool | Out-Null
        } else {
            foreach ($module in @('Microsoft.Dynamics.Nav.Management', 'Microsoft.Dynamics.Nav.Apps.Management', 'Microsoft.BusinessCentral.Management', 'Microsoft.BusinessCentral.Apps.Management')) {
                foreach ($extension in @('.psd1', '.psm1', '.dll')) {
                    $candidate = Join-Path $folder.FullName ($module + $extension)
                    if (Test-Path -LiteralPath $candidate -PathType Leaf) {
                        Import-Module -Name $candidate -DisableNameChecking -Force | Out-Null
                        break
                    }
                }
            }
        }
        $instance = Get-NAVServerInstance | Select-Object -First 1
        if ($null -eq $instance) { throw 'The container has no Business Central server instance.' }
        $instanceName = ($instance.ServerInstance -split '\$')[-1]

        function Write-Result($value) {
            Write-Output ('AWB-RESULT:' + (ConvertTo-Json -InputObject $value -Depth 6 -Compress))
        }
        """;

    /// <summary>
    /// Says which server instance runs, its version, which apps are published, and which
    /// test framework apps the artifact carries (everything under the artifact's application
    /// folders whose path says test, apart from Microsoft's own test suites, which a test run
    /// never needs and which would take minutes to read).
    /// </summary>
    public const string Inspect = LoadModule + """

        try {
            $published = @(Get-NAVAppInfo -ServerInstance $instanceName | ForEach-Object { $_.AppId.Value.ToString() })
            $candidates = @()
            $folders = @(Get-ChildItem -Path 'C:\Applications.*' -Directory -ErrorAction SilentlyContinue) + @(Get-Item -Path 'C:\Applications' -ErrorAction SilentlyContinue)
            foreach ($root in $folders) {
                if ($null -eq $root) { continue }
                foreach ($file in Get-ChildItem -Path $root.FullName -Filter '*.app' -Recurse -File -ErrorAction SilentlyContinue) {
                    if ($file.FullName -notmatch 'test') { continue }
                    if ($file.Name -like 'Microsoft_Tests-*' -and $file.Name -notlike 'Microsoft_Tests-TestLibraries*') { continue }
                    try {
                        $info = Get-NAVAppInfo -Path $file.FullName
                        $candidates += [pscustomobject]@{
                            id = $info.AppId.Value.ToString()
                            name = $info.Name
                            publisher = $info.Publisher
                            version = $info.Version.ToString()
                            path = $file.FullName
                            dependencies = @($info.Dependencies | ForEach-Object { $_.AppId.ToString() })
                        }
                    } catch {
                        # An app the cmdlet cannot read is not one a test run can publish.
                    }
                }
            }
            Write-Result ([pscustomobject]@{
                ok = $true
                instance = $instanceName
                version = $instance.Version
                published = $published
                artifactApps = $candidates
            })
        } catch {
            Write-Result ([pscustomobject]@{ ok = $false; message = $_.Exception.Message })
        }
        """;

    /// <summary>
    /// Publishes, syncs and installs each app of <see cref="PublishListFile"/> in order, on
    /// tenant <c>default</c>, and stops at the first that fails, naming it.
    /// </summary>
    public const string Publish = LoadModule + """

        $published = @()
        $current = $null
        try {
            $list = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'awb-publish.json') -Raw | ConvertFrom-Json
            foreach ($app in $list) {
                $current = $app.name
                Publish-NAVApp -ServerInstance $instanceName -Path $app.path -SkipVerification | Out-Null
                Sync-NAVApp -ServerInstance $instanceName -Name $app.name -Publisher $app.publisher -Version $app.version -Tenant 'default' | Out-Null
                Install-NAVApp -ServerInstance $instanceName -Name $app.name -Publisher $app.publisher -Version $app.version -Tenant 'default' | Out-Null
                $published += $app.name
                Write-Output ('Published ' + $app.name + ' ' + $app.version + '.')
            }
            Write-Result ([pscustomobject]@{ ok = $true; published = $published })
        } catch {
            Write-Result ([pscustomobject]@{ ok = $false; app = $current; message = $_.Exception.Message; published = $published })
        }
        """;
}

/// <summary>Reads the result line of a <see cref="TestContainerScripts"/> script.</summary>
public static class TestContainerOutput
{
    /// <summary>The JSON after the last result marker, or null when the script printed none.</summary>
    public static System.Text.Json.JsonElement? Result(string output)
    {
        var line = output.Split('\n').Select(l => l.Trim()).LastOrDefault(l => l.StartsWith(TestContainerScripts.ResultMarker, StringComparison.Ordinal));
        if (line is null) return null;
        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(line[TestContainerScripts.ResultMarker.Length..]);
            return document.RootElement.Clone();
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }
}
