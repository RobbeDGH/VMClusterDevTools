using System.Net.NetworkInformation;

namespace VMClusterDevTools.Services;

public sealed record AgentReachabilityResult(bool IsReachable, string Detail);

public static class AgentReachability
{
    public static async Task<AgentReachabilityResult> CheckAsync(string hostname, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        using var ping = new Ping();
        try
        {
            var reply = await ping.SendPingAsync(hostname, 1000).WaitAsync(ct);
            return reply.Status == IPStatus.Success
                ? new AgentReachabilityResult(true, $"{reply.RoundtripTime} ms")
                : new AgentReachabilityResult(false, reply.Status.ToString());
        }
        catch (PingException ex)
        {
            return new AgentReachabilityResult(false, ex.InnerException?.Message ?? ex.Message);
        }
    }
}
