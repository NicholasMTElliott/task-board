using Microsoft.Extensions.Logging.Abstractions;
using TaskBoard.Worker.Clients;

namespace TaskBoard.Worker.Tests.Clients;

/// <summary>The proxy and both gateways must be attached to every agent slot network (P3-6).</summary>
public class EgressCheckSlotsTests
{
    private static readonly string[] Slots = ["aiboard-slot-01", "aiboard-slot-02", "aiboard-slot-03"];

    private static string Networks(params string[] names) => "{" + string.Join(",", names.Select(n => $"\"{n}\":{{}}")) + "}";

    private static readonly string Full = Networks(["aiboard-agents", "aiboard-egress", "aiboard-tools", .. Slots]);
    private static readonly string MissingOne = Networks(["aiboard-agents", "aiboard-egress", "aiboard-tools", Slots[0], Slots[1]]);

    /// <summary>Every docker call answers like a healthy stack whose containers all report <paramref name="networks"/>.</summary>
    private static ProcessRunnerDelegate Docker(string networks) =>
        (_, args, _, _, _, _, _, _, _) => Task.FromResult(args[0] switch
        {
            "network" => (0, "true false\n", ""),
            "exec" => (0, "3\n", ""),
            // The proxy inspect has two parts (running, networks); the gateways have four.
            _ when args[1] == AgentRunProfile.ProxyContainer => (0, $"true|{networks}\n", ""),
            _ => (0, $"true|healthy|3|{networks}\n", ""),
        });

    private static EgressCheck Check(string networks, IReadOnlyList<string>? slots = null) =>
        new(true, Docker(networks), NullLogger<EgressCheck>.Instance, slots ?? Slots);

    [Fact]
    public async Task ProxyOnEverySlot_Passes() =>
        await Check(Full).EnsureAsync(false, CancellationToken.None);

    [Fact]
    public async Task ProxyMissingOneSlot_Throws_NamingTheSlotAndTheFix()
    {
        var ex = await Assert.ThrowsAsync<EgressUnavailableException>(() => Check(MissingOne).EnsureAsync(false, CancellationToken.None));

        Assert.Contains("aiboard-slot-03", ex.Message);
        Assert.Contains("1 of 3", ex.Message);
        Assert.Contains("pwsh scripts/egress-proxy.ps1 up", ex.Message);
    }

    [Fact]
    public async Task ModelGatewayOnEverySlot_Passes_AndMissingOneThrows()
    {
        await Check(Full).EnsureModelGatewayAsync(CancellationToken.None);

        var ex = await Assert.ThrowsAsync<EgressUnavailableException>(() => Check(MissingOne).EnsureModelGatewayAsync(CancellationToken.None));
        Assert.Contains("model gateway", ex.Message);
        Assert.Contains("aiboard-slot-03", ex.Message);
    }

    [Fact]
    public async Task ToolGatewayOnEverySlot_Passes_AndMissingOneThrows()
    {
        await Check(Full).EnsureToolGatewayAsync(CancellationToken.None);

        var ex = await Assert.ThrowsAsync<EgressUnavailableException>(() => Check(MissingOne).EnsureToolGatewayAsync(CancellationToken.None));
        Assert.Contains("tool gateway", ex.Message);
    }

    [Fact]
    public async Task EmptySlotList_ChecksNoSlot_ButOmittingTheListThrows()
    {
        var check = new EgressCheck(true, Docker(MissingOne), NullLogger<EgressCheck>.Instance, []);
        await check.EnsureAsync(false, CancellationToken.None);

        Assert.Throws<ArgumentNullException>(() => new EgressCheck(true, Docker(MissingOne), NullLogger<EgressCheck>.Instance));
    }

    [Fact]
    public void ProductionSlotNames_AreTheSixteenComposeSlots() =>
        Assert.Equal(16, NetworkSlots.DefaultSlotNames().Distinct().Count());
}
