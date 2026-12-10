using Microsoft.Extensions.Configuration;
using TaskBoard.Worker.Clients;

namespace TaskBoard.Worker.Tests.Clients;

public class DockerClaudeAgentOptionsTests
{
    [Fact]
    public void DockerClaudeAgentOptions_Defaults_AreCorrect()
    {
        var opts = new DockerClaudeAgentOptions();

        Assert.Equal("aiboard-agent-sandbox:latest", opts.ImageName);
        Assert.Equal("", opts.ContainerUser);
        Assert.Equal("6g", opts.MemoryLimit);
        Assert.Equal("2", opts.CpuLimit);
        Assert.Equal(1024, opts.PidsLimit);
        Assert.Equal("512m", opts.TmpSize);
        Assert.Equal("1g", opts.HomeSize);
        Assert.Equal(1000, opts.AgentUid);
        Assert.Equal(1000, opts.AgentGid);
        Assert.Null(opts.CredentialPath);
        Assert.True(opts.ReuseContainer);
        Assert.Equal("aiboard-run", opts.ContainerNamePrefix);
        Assert.Equal("/mnt/aiboard/prompts", opts.PromptMountPoint);
        Assert.Equal(10.00m, opts.MaxBudgetUsd);
        Assert.Equal(7200, opts.TimeoutSeconds);
        Assert.Equal(1200, opts.InactivityTimeoutSeconds);
        Assert.Empty(opts.AdditionalMounts);
        Assert.Empty(opts.PerformanceVolumes);
        Assert.Equal("agent:agent", opts.PerformanceVolumeOwner);
    }

    [Fact]
    public void DockerClaudeAgentOptions_RemovedNetworkAndSocketOptions_NoLongerExist()
    {
        var props = typeof(DockerAgentOptionsBase).GetProperties().Select(p => p.Name).ToHashSet();
        foreach (var removed in new[] { "NetworkMode", "MountHostDockerSocket", "HostDockerSocketPath", "ContainerDockerSocketPath", "GroupAdd" })
            Assert.DoesNotContain(removed, props);
    }

    [Fact]
    public void DockerClaudeAgentOptions_SectionName_IsDockerAgentsClaude()
    {
        Assert.Equal("DockerAgents:Claude", DockerClaudeAgentOptions.SectionName);
    }

    [Fact]
    public void DockerClaudeAgentOptions_LegacySectionName_IsDocker()
    {
        Assert.Equal("Docker", DockerClaudeAgentOptions.LegacySectionName);
    }

    [Fact]
    public void DockerClaudeAgentOptions_BindsAllScalarPropertiesFromConfiguration()
    {
        var configValues = new Dictionary<string, string?>
        {
            ["DockerAgents:Claude:ImageName"] = "custom-sandbox:2.0",
            ["DockerAgents:Claude:MemoryLimit"] = "4g",
            ["DockerAgents:Claude:CpuLimit"] = "2.0",
            ["DockerAgents:Claude:PidsLimit"] = "512",
            ["DockerAgents:Claude:TmpSize"] = "256m",
            ["DockerAgents:Claude:HomeSize"] = "2g",
            ["DockerAgents:Claude:AgentUid"] = "1001",
            ["DockerAgents:Claude:AgentGid"] = "1002",
            ["DockerAgents:Claude:ContainerUser"] = "agent",
            ["DockerAgents:Claude:CredentialPath"] = "/home/user/.claude",
            ["DockerAgents:Claude:PerformanceVolumeOwner"] = "1001:1001",
        };

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(configValues)
            .Build();

        var opts = new DockerClaudeAgentOptions();
        config.GetSection(DockerClaudeAgentOptions.SectionName).Bind(opts);

        Assert.Equal("custom-sandbox:2.0", opts.ImageName);
        Assert.Equal("4g", opts.MemoryLimit);
        Assert.Equal("2.0", opts.CpuLimit);
        Assert.Equal(512, opts.PidsLimit);
        Assert.Equal("256m", opts.TmpSize);
        Assert.Equal("2g", opts.HomeSize);
        Assert.Equal(1001, opts.AgentUid);
        Assert.Equal(1002, opts.AgentGid);
        Assert.Equal("agent", opts.ContainerUser);
        Assert.Equal("/home/user/.claude", opts.CredentialPath);
        Assert.Equal("1001:1001", opts.PerformanceVolumeOwner);
    }

    [Fact]
    public void DockerClaudeAgentOptions_PerformanceVolumes_BindsListFromConfiguration()
    {
        var configValues = new Dictionary<string, string?>
        {
            ["DockerAgents:Claude:PerformanceVolumes:0"] = "node_modules",
            ["DockerAgents:Claude:PerformanceVolumes:1"] = ".pnpm-store",
        };

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(configValues)
            .Build();

        var opts = new DockerClaudeAgentOptions();
        config.GetSection(DockerClaudeAgentOptions.SectionName).Bind(opts);

        Assert.Equal(["node_modules", ".pnpm-store"], opts.PerformanceVolumes);
    }

    [Fact]
    public void DockerClaudeAgentOptions_AdditionalMounts_BindsDictionaryFromConfiguration()
    {
        var configValues = new Dictionary<string, string?>
        {
            ["DockerAgents:Claude:AdditionalMounts:workspace:HostPath"] = "/host/data",
            ["DockerAgents:Claude:AdditionalMounts:workspace:ContainerPath"] = "/container/data",
            ["DockerAgents:Claude:AdditionalMounts:workspace:ReadOnly"] = "false",
            ["DockerAgents:Claude:AdditionalMounts:tools:HostPath"] = "/host/tools",
            ["DockerAgents:Claude:AdditionalMounts:tools:ContainerPath"] = "/container/tools",
            ["DockerAgents:Claude:AdditionalMounts:tools:ReadOnly"] = "true",
        };

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(configValues)
            .Build();

        var opts = new DockerClaudeAgentOptions();
        config.GetSection(DockerClaudeAgentOptions.SectionName).Bind(opts);

        Assert.Equal(2, opts.AdditionalMounts.Count);
        Assert.True(opts.AdditionalMounts.ContainsKey("workspace"));
        Assert.Equal("/host/data", opts.AdditionalMounts["workspace"].HostPath);
        Assert.Equal("/container/data", opts.AdditionalMounts["workspace"].ContainerPath);
        Assert.False(opts.AdditionalMounts["workspace"].ReadOnly);
        Assert.True(opts.AdditionalMounts.ContainsKey("tools"));
        Assert.Equal("/host/tools", opts.AdditionalMounts["tools"].HostPath);
        Assert.True(opts.AdditionalMounts["tools"].ReadOnly);
    }

    [Fact]
    public void DockerClaudeAgentOptions_EmptyAdditionalMounts_RemainsEmpty()
    {
        var configValues = new Dictionary<string, string?>
        {
            ["DockerAgents:Claude:ImageName"] = "myimage:latest",
        };

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(configValues)
            .Build();

        var opts = new DockerClaudeAgentOptions();
        config.GetSection(DockerClaudeAgentOptions.SectionName).Bind(opts);

        Assert.Empty(opts.AdditionalMounts);
    }

    [Fact]
    public void DockerClaudeAgentOptions_Limits_KeepDefaultsWhenNotSet()
    {
        var configValues = new Dictionary<string, string?>
        {
            ["DockerAgents:Claude:ImageName"] = "myimage:latest",
        };

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(configValues)
            .Build();

        var opts = new DockerClaudeAgentOptions();
        config.GetSection(DockerClaudeAgentOptions.SectionName).Bind(opts);

        Assert.Equal("6g", opts.MemoryLimit);
        Assert.Equal("2", opts.CpuLimit);
    }

    [Fact]
    public void DockerClaudeAgentOptions_PartialConfig_PreservesDefaults()
    {
        var configValues = new Dictionary<string, string?>
        {
            ["DockerAgents:Claude:MemoryLimit"] = "8g",
        };

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(configValues)
            .Build();

        var opts = new DockerClaudeAgentOptions();
        config.GetSection(DockerClaudeAgentOptions.SectionName).Bind(opts);

        Assert.Equal("aiboard-agent-sandbox:latest", opts.ImageName);
        Assert.Equal("8g", opts.MemoryLimit);
    }

    [Fact]
    public void DockerClaudeAgentOptions_LegacyDockerSection_StillBinds()
    {
        var configValues = new Dictionary<string, string?>
        {
            ["Docker:ImageName"] = "legacy-sandbox:1.0",
            ["Docker:MemoryLimit"] = "3g",
        };

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(configValues)
            .Build();

        var opts = new DockerClaudeAgentOptions();
        config.GetSection(DockerClaudeAgentOptions.LegacySectionName).Bind(opts);

        Assert.Equal("legacy-sandbox:1.0", opts.ImageName);
        Assert.Equal("3g", opts.MemoryLimit);
    }

    [Fact]
    public void DockerClaudeAgentOptions_NewSectionOverridesLegacy()
    {
        var configValues = new Dictionary<string, string?>
        {
            ["Docker:ImageName"] = "legacy-sandbox:1.0",
            ["Docker:MemoryLimit"] = "3g",
            ["DockerAgents:Claude:ImageName"] = "new-sandbox:2.0",
        };

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(configValues)
            .Build();

        var opts = new DockerClaudeAgentOptions();
        config.GetSection(DockerClaudeAgentOptions.LegacySectionName).Bind(opts);
        config.GetSection(DockerClaudeAgentOptions.SectionName).Bind(opts);

        Assert.Equal("new-sandbox:2.0", opts.ImageName);
        Assert.Equal("3g", opts.MemoryLimit);
    }
}
