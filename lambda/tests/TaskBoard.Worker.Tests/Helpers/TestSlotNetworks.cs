using TaskBoard.Worker.Clients;

namespace TaskBoard.Worker.Tests.Helpers;

/// <summary>
/// Throwaway stand-ins for the compose slot networks (P3-6): internal, no IPv6, one /28 each, named with a test prefix and
/// taken from 10.214.0.0/16 (never the owner's 10.213.0.0/24 slots, whose names tests also never use).
/// </summary>
public static class TestSlotNetworks
{
    /// <summary>Creates the network; "" on success, else why not. Retries other /28s when the range is taken (another test run).</summary>
    public static async Task<string> CreateAsync(string name)
    {
        var last = "";
        for (var attempt = 0; attempt < 12; attempt++)
        {
            var subnet = $"10.214.{Random.Shared.Next(1, 250)}.{Random.Shared.Next(0, 16) * 16}/28";
            var (code, _, err) = await ProcessRunner.RunProcessAsync("docker",
                ["network", "create", "--internal", "--subnet", subnet, name],
                Directory.GetCurrentDirectory(), 60, CancellationToken.None, agentName: "test slot network");
            if (code == 0) return "";
            last = err.Trim();
            // A name clash is a bug of the test, not something another subnet fixes.
            if (!last.Contains("overlap", StringComparison.OrdinalIgnoreCase) && !last.Contains("Pool overlaps", StringComparison.OrdinalIgnoreCase)) break;
        }
        return $"network create {name} failed: {last}";
    }

    /// <summary>
    /// Raw TCP connect from a shell inside a container (bash /dev/tcp: curl would follow HTTP_PROXY). Prints
    /// <c>target=… rc=…</c> where rc 0 = connected, 124 = timed out, anything else = refused or unreachable; the shell's own
    /// message follows so a test can tell "refused" from "the probe tool failed".
    /// </summary>
    public static string TcpProbeScript(string host, int port, int seconds = 4) =>
        $"msg=$(timeout {seconds} bash -c 'exec 3<>/dev/tcp/{host}/{port}' 2>&1); rc=$?; echo \"target={host} rc=$rc msg=$msg\"";
}
