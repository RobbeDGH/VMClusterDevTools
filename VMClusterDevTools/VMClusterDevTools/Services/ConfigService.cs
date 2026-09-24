using System.Text;
using VMClusterDevTools.Models;

namespace VMClusterDevTools.Services;

public record AgentConfigInfo(string AgentName, string? DataMinerId, string? NodeId, string? Error);

public sealed class ConfigService
{
    private const string DataMinerConfigPath = @"C:\Skyline DataMiner\DataMiner.xml";
    private const string NodeIdPath = @"C:\ProgramData\Skyline Communications\DxMs Shared\Data\NodeId.txt";

    private readonly RemoteCommandRunner _remoteCommandRunner;

    public ConfigService(AppConfig appConfig)
    {
        _remoteCommandRunner = new RemoteCommandRunner(appConfig.PsExecPath, appConfig.UseWinRm);
    }

    public async Task<AgentConfigInfo> GetAgentConfigAsync(string hostname, CancellationToken ct)
    {
        try
        {
            var result = await _remoteCommandRunner.RunAsync(hostname, BuildCommand(), ct);
            if (result.ExitCode != 0)
                throw new InvalidOperationException(FirstLine(result.Output));

            var values = result.Output
                .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
                .Select(line => line.Split('\t', 2))
                .Where(parts => parts.Length == 2)
                .ToDictionary(parts => parts[0], parts => parts[1], StringComparer.OrdinalIgnoreCase);

            if (!values.TryGetValue("Dmaid", out var dataMinerId) ||
                !values.TryGetValue("NodeId", out var nodeId))
                throw new InvalidOperationException("The remote command returned an unexpected response.");

            return new AgentConfigInfo(hostname, dataMinerId, nodeId, null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new AgentConfigInfo(hostname, null, null, ex.Message);
        }
    }

    private static string BuildCommand()
    {
        const string script = $$"""
            $ErrorActionPreference = 'Stop'
            $xml = [xml](Get-Content -Raw -LiteralPath '{{DataMinerConfigPath}}')
            $dataMinerId = $xml.SelectSingleNode("/*[local-name()='DataMiner']/@id").Value
            $nodeId = (Get-Content -Raw -LiteralPath '{{NodeIdPath}}').Trim()
            Write-Output ("Dmaid`t" + $dataMinerId)
            Write-Output ("NodeId`t" + $nodeId)
            """;

        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
        return $"powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand {encoded}";
    }

    private static string FirstLine(string output) =>
        output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()
        ?? "The remote command failed.";
}
