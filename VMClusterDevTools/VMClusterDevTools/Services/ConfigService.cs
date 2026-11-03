using System.IO;
using System.IO.Compression;
using System.Text;
using VMClusterDevTools.Models;

namespace VMClusterDevTools.Services;

public record AgentConfigInfo(
    string AgentName,
    string? ServerVersion,
    string? WebVersion,
    string? DataMinerId,
    string? NodeId,
    string? IpAddresses,
    bool? SwarmingEnabled,
    string? DatabaseType,
    string? Failover,
    string? Softlaunch,
    string? DxMs,
    string? Error);

public sealed class ConfigService
{
    private const string BuildInfoPath = @"C:\Skyline DataMiner\Files\buildinfo.bin";
    private const string VersionInfoWebPath = @"C:\Skyline DataMiner\Upgrades\VersionInfoWeb.json";
    private const string DataMinerConfigPath = @"C:\Skyline DataMiner\DataMiner.xml";
    private const string NodeIdPath = @"C:\ProgramData\Skyline Communications\DxMs Shared\Data\NodeId.txt";
    private const string SwarmingConfigPath = @"C:\Skyline DataMiner\Swarming.xml";
    private const string DatabaseConfigPath = @"C:\Skyline DataMiner\DB.xml";
    private const string SoftlaunchConfigPath = @"C:\Skyline DataMiner\SoftLaunchOptions.xml";

    private readonly RemoteCommandRunner _remoteCommandRunner;

    public ConfigService(AppConfig appConfig)
    {
        _remoteCommandRunner = new RemoteCommandRunner(appConfig.PsExecPath, appConfig.UseWinRm);
    }

    public async Task<AgentConfigInfo> GetAgentConfigAsync(string hostname, CancellationToken ct)
    {
        try
        {
            var reachability = await AgentReachability.CheckAsync(hostname, ct);
            if (!reachability.IsReachable)
                return new AgentConfigInfo(hostname, null, null, null, null, null, null, null, null, null, null,
                    $"Agent is unreachable: {reachability.Detail}");

            var arguments = BuildPowerShellArguments();
            var command = $"powershell.exe {arguments}";
            var result = await _remoteCommandRunner.RunPowerShellAsync(hostname, arguments, ct);
            if (result.Transport == RemoteTransport.WinRm && !ContainsConfigurationValue(result.Output))
                result = await _remoteCommandRunner.RunViaPsExecAsync(hostname, command, ct);

            if (result.ExitCode != 0 && string.IsNullOrWhiteSpace(result.Output))
                throw new InvalidOperationException("The remote command failed.");

            var values = result.Output
                .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
                .Select(line => line.Split('\t', 2))
                .Where(parts => parts.Length == 2)
                .ToDictionary(parts => parts[0], parts => parts[1], StringComparer.OrdinalIgnoreCase);

            values.TryGetValue("ServerVersion", out var serverVersion);
            values.TryGetValue("WebVersion", out var webVersion);
            values.TryGetValue("Dmaid", out var dataMinerId);
            values.TryGetValue("NodeId", out var nodeId);
            values.TryGetValue("IpAddresses", out var ipAddresses);
            values.TryGetValue("SwarmingEnabled", out var swarmingValue);
            values.TryGetValue("DatabaseType", out var databaseType);
            values.TryGetValue("Failover", out var failover);
            values.TryGetValue("Softlaunch", out var softlaunch);
            values.TryGetValue("DxMs", out var dxMs);
            values.TryGetValue("Errors", out var errors);

            bool? swarmingEnabled = null;
            if (swarmingValue is not null)
            {
                if (!bool.TryParse(swarmingValue, out var parsedSwarmingEnabled))
                    errors = AddError(errors, "Swarming: invalid enabled value");
                else
                    swarmingEnabled = parsedSwarmingEnabled;
            }

            if (serverVersion is null && webVersion is null && dataMinerId is null && nodeId is null && ipAddresses is null && swarmingEnabled is null && databaseType is null &&
                failover is null &&
                softlaunch is null && dxMs is null && errors is null)
                errors = "The remote command returned no configuration values.";

            return new AgentConfigInfo(
                hostname,
                string.IsNullOrWhiteSpace(serverVersion) ? null : serverVersion,
                string.IsNullOrWhiteSpace(webVersion) ? null : webVersion,
                dataMinerId,
                nodeId,
                string.IsNullOrWhiteSpace(ipAddresses) ? null : ipAddresses.Replace('|', '\n'),
                swarmingEnabled,
                string.IsNullOrWhiteSpace(databaseType) ? null : databaseType.Replace('|', '\n'),
                failover,
                string.IsNullOrWhiteSpace(softlaunch) ? null : softlaunch.Replace('|', '\n'),
                string.IsNullOrWhiteSpace(dxMs) ? null : dxMs.Replace('|', '\n'),
                errors);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new AgentConfigInfo(hostname, null, null, null, null, null, null, null, null, null, null, ex.Message);
        }
    }

    private static string BuildPowerShellArguments()
    {
        const string script = $$"""
            $ErrorActionPreference = 'Stop'
            $errors = [System.Collections.Generic.List[string]]::new()
            try {
                if (Test-Path -LiteralPath '{{BuildInfoPath}}') {
                    $stream = [System.IO.File]::Open(
                        '{{BuildInfoPath}}',
                        [System.IO.FileMode]::Open,
                        [System.IO.FileAccess]::Read,
                        [System.IO.FileShare]::ReadWrite)
                    try {
                        $reader = [System.IO.BinaryReader]::new($stream)
                        try {
                            $null = $reader.ReadInt32()
                            $null = $reader.ReadInt32()
                            Write-Output ("ServerVersion`t" + $reader.ReadString().Trim())
                        } finally {
                            $reader.Dispose()
                        }
                    } finally {
                        $stream.Dispose()
                    }
                } else {
                    Write-Output "ServerVersion`t"
                }
            } catch {
                $errors.Add("Server version: " + $_.Exception.Message)
            }
            try {
                if (Test-Path -LiteralPath '{{VersionInfoWebPath}}') {
                    $webVersion = (Get-Content -Raw -LiteralPath '{{VersionInfoWebPath}}' | ConvertFrom-Json).packageVersion
                    Write-Output ("WebVersion`t" + $webVersion)
                } else {
                    Write-Output "WebVersion`t"
                }
            } catch {
                $errors.Add("Web version: " + $_.Exception.Message)
            }
            try {
                $xml = [xml](Get-Content -Raw -LiteralPath '{{DataMinerConfigPath}}')
                Write-Output ("Dmaid`t" + $xml.SelectSingleNode("/*[local-name()='DataMiner']/@id").Value)
            } catch {
                $errors.Add("DataMiner ID: " + $_.Exception.Message)
            }
            try {
                Write-Output ("NodeId`t" + (Get-Content -Raw -LiteralPath '{{NodeIdPath}}').Trim())
            } catch {
                $errors.Add("Node ID: " + $_.Exception.Message)
            }
            try {
                $ipAddresses = @(Get-NetIPAddress -AddressFamily IPv4 -ErrorAction Stop |
                    Where-Object { $_.IPAddress -notlike '127.*' } |
                    Select-Object -ExpandProperty IPAddress |
                    Sort-Object -Unique)
                Write-Output ("IpAddresses`t" + ($ipAddresses -join '|'))
            } catch {
                $errors.Add("IP addresses: " + $_.Exception.Message)
            }
            try {
                $swarmingXml = [xml](Get-Content -Raw -LiteralPath '{{SwarmingConfigPath}}')
                Write-Output ("SwarmingEnabled`t" + $swarmingXml.SelectSingleNode("/*[local-name()='Swarming']/@enabled").Value)
            } catch {
                if ($_.Exception -is [System.IO.FileNotFoundException] -or $_.Exception.Message -like "*Cannot find path*") {
                    Write-Output "SwarmingEnabled`tFalse"
                } else {
                    $errors.Add("Swarming: " + $_.Exception.Message)
                }
            }
            try {
                $databaseXml = [xml](Get-Content -Raw -LiteralPath '{{DatabaseConfigPath}}')
                $databaseTypes = @(
                    $databaseXml.SelectNodes("/*[local-name()='DataBases']/*[local-name()='DataBase'][translate(@active,'TRUE','true')='true']/@type") |
                    ForEach-Object { $_.Value } |
                    Where-Object { -not [string]::IsNullOrWhiteSpace($_) } |
                    Sort-Object -Unique
                )
                Write-Output ("DatabaseType`t" + ($databaseTypes -join '|'))
            } catch {
                $errors.Add("Database: " + $_.Exception.Message)
            }
            try {
                $dmsXml = [xml](Get-Content -Raw -LiteralPath 'C:\Skyline DataMiner\DMS.xml')
                $failover = $dmsXml.SelectSingleNode("/*[local-name()='DMS']/*[local-name()='Failover'][translate(@active,'TRUE','true')='true'][1]")
                if ($null -eq $failover) {
                    Write-Output "Failover`tFalse"
                } else {
                    $state = $failover.SelectSingleNode("*[local-name()='State']/@state").Value
                    Write-Output ("Failover`t" + ($(if ([string]::IsNullOrWhiteSpace($state)) { 'Unknown' } else { $state })))
                }
            } catch {
                $errors.Add("Failover: " + $_.Exception.Message)
            }
            try {
                $softlaunchXml = [xml](Get-Content -Raw -LiteralPath '{{SoftlaunchConfigPath}}')
                $softlaunchEntries = @($softlaunchXml.SelectNodes("/*[local-name()='SLNet']/*") |
                    Where-Object { $_.InnerText -eq 'true' } |
                    ForEach-Object { $_.LocalName })
                Write-Output ("Softlaunch`t" + ($softlaunchEntries -join '|'))
            } catch {
                if ($_.Exception -isnot [System.IO.FileNotFoundException] -and $_.Exception.Message -notlike "*Cannot find path*") {
                    $errors.Add("Softlaunch: " + $_.Exception.Message)
                } else {
                    Write-Output "Softlaunch`t"
                }
            }
            try {
                $uninstallPaths = @(
                    'HKLM:\Software\Microsoft\Windows\CurrentVersion\Uninstall\*',
                    'HKLM:\Software\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\*',
                    'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\*'
                )
                $dxMsEntries = @(
                    foreach ($path in $uninstallPaths) {
                        Get-ItemProperty -Path $path -ErrorAction SilentlyContinue |
                            Where-Object {
                                $_.DisplayName -like 'DataMiner *' -and
                                -not [string]::IsNullOrWhiteSpace($_.DisplayVersion)
                            } |
                            ForEach-Object {
                                '{0} {1}' -f $_.DisplayName.Substring(9), $_.DisplayVersion
                            }
                    }
                ) | Sort-Object -Unique
                Write-Output ("DxMs`t" + ($dxMsEntries -join '|'))
            } catch {
                $errors.Add("DxMs: " + $_.Exception.Message)
            }
            if ($errors.Count -gt 0) {
                Write-Output ("Errors`t" + ($errors -join " | "))
                exit 1
            }
            """;

        var compressedScript = CompressScript(script);
        var command = $"$bytes=[Convert]::FromBase64String('{compressedScript}');" +
                      "$memoryStream=[IO.MemoryStream]::new($bytes);" +
                      "$gzipStream=[IO.Compression.GzipStream]::new($memoryStream,[IO.Compression.CompressionMode]::Decompress);" +
                      "$reader=[IO.StreamReader]::new($gzipStream,[Text.Encoding]::Unicode);" +
                      "& ([scriptblock]::Create($reader.ReadToEnd()))";
        return $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -Command \"{command}\"";
    }

    private static string CompressScript(string script)
    {
        using var compressedStream = new MemoryStream();
        using (var gzipStream = new GZipStream(compressedStream, CompressionLevel.Optimal, leaveOpen: true))
        {
            var bytes = Encoding.Unicode.GetBytes(script);
            gzipStream.Write(bytes);
        }

        return Convert.ToBase64String(compressedStream.ToArray());
    }

    private static bool ContainsConfigurationValue(string output) =>
        output
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Any(line => line.Contains('\t'));

    private static string AddError(string? existing, string message) =>
        string.IsNullOrWhiteSpace(existing) ? message : $"{existing} | {message}";

}
