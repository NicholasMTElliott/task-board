using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using TaskBoard.Worker.Clients;

namespace TaskBoard.Worker.Tests.Clients;

/// <summary>The container hands every Docker executor the slot source (P3-6); a registration that is lost must show up here.</summary>
public class NetworkSlotsWiringTests
{
    private static ServiceProvider Build(bool withSlots, IDictionary<string, string?>? config = null)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(config ?? new Dictionary<string, string?>()).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(Helpers.TestProject.Key);
        services.Configure<DockerClaudeAgentOptions>(_ => { });
        services.Configure<DockerCodexAgentOptions>(_ => { });
        services.Configure<DockerClaudeQwenAgentOptions>(_ => { });
        if (withSlots) services.AddNetworkSlots(configuration);
        services.AddSingleton<DockerClaudeAgentExecutor>();
        services.AddSingleton<DockerClaudeQwenAgentExecutor>();
        services.AddSingleton<DockerCodexAgentExecutor>();
        return services.BuildServiceProvider();
    }

    [Fact]
    public void EveryDockerExecutor_GetsTheSameNetworkSlots_FromTheContainer()
    {
        using var sp = Build(withSlots: true);

        var slots = sp.GetRequiredService<INetworkSlots>();
        Assert.IsType<NetworkSlots>(slots);
        Assert.Same(slots, sp.GetRequiredService<DockerClaudeAgentExecutor>().Slots);
        Assert.Same(slots, sp.GetRequiredService<DockerClaudeQwenAgentExecutor>().Slots);
        Assert.Same(slots, sp.GetRequiredService<DockerCodexAgentExecutor>().Slots);
        Assert.Equal(NetworkSlots.DefaultSlotNames(), ((NetworkSlots)slots).SlotNames);
    }

    [Fact]
    public void WithoutTheRegistration_TheContainerHasNoSlots_SoStartupsRequiredServiceLookupFails()
    {
        using var sp = Build(withSlots: false);

        Assert.Throws<InvalidOperationException>(() => sp.GetRequiredService<INetworkSlots>());
        Assert.Null(sp.GetRequiredService<DockerCodexAgentExecutor>().Slots); // and such an executor refuses to run (token tests)
    }

    [Fact]
    public void TheWaitSetting_ReachesTheOptions()
    {
        using var sp = Build(withSlots: true, new Dictionary<string, string?> { [NetworkSlotOptions.WaitSecondsKey] = "42" });

        Assert.Equal(42, sp.GetRequiredService<NetworkSlotOptions>().WaitSeconds);
    }
}
