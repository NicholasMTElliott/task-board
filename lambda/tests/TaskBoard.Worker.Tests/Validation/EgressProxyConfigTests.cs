using System.Text.RegularExpressions;

namespace TaskBoard.Worker.Tests.Validation;

/// <summary>
/// Lints the shipped egress proxy config (docker/egress-proxy, docker-compose.yml). The properties checked here
/// are what the isolation relies on: allow rules in a fixed order, a final deny, no ACL that resolves names or
/// reverse-looks-up addresses, no direct-routing escapes.
/// </summary>
public class EgressProxyConfigTests
{
    private static readonly string RepoRoot = FindRepoRoot();

    private static string Read(string rel) => File.ReadAllText(Path.Combine(RepoRoot, rel.Replace('/', Path.DirectorySeparatorChar)));

    private static string[] Directives(string text) =>
        text.Replace("\r", "").Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0 && !l.StartsWith('#')).ToArray();

    private static string[] Entries(string rel) => Directives(Read(rel));

    [Fact]
    public void Squid_HttpAccessRules_AreExactlyTheExpectedOrderedList()
    {
        var rules = Directives(Read("docker/egress-proxy/squid.conf")).Where(l => l.StartsWith("http_access ")).ToArray();
        Assert.Equal(new[]
        {
            "http_access deny manager",
            "http_access allow CONNECT ssl_port allowed",
            "http_access allow !CONNECT model_port localmodels",
            "http_access deny all",
        }, rules);
    }

    [Fact]
    public void Squid_Acls_AreDomainAndPortOnly_NoNameResolvingOrReverseLookupTypes()
    {
        var acls = Directives(Read("docker/egress-proxy/squid.conf")).Where(l => l.StartsWith("acl ")).ToArray();
        Assert.NotEmpty(acls);
        foreach (var acl in acls)
        {
            var type = acl.Split(' ', StringSplitOptions.RemoveEmptyEntries)[2];
            Assert.Contains(type, new[] { "dstdomain", "port", "method" });
        }
        // dstdomain with -n: no reverse lookups of the destination address.
        Assert.All(acls.Where(a => a.Contains(" dstdomain ")), a => Assert.Contains("dstdomain -n ", a));
        Assert.Contains(acls, a => a.Contains("/etc/aiboard/egress/allowlist.txt"));
        Assert.Contains("acl ssl_port port 443", acls.Select(a => Regex.Replace(a, @"\s+", " ")));
        Assert.Contains("acl model_port port 8080", acls.Select(a => Regex.Replace(a, @"\s+", " ")));
    }

    [Fact]
    public void Squid_HasHeaderHygiene_LongReadTimeout_NoCache_AndNoDirectRoutingEscapes()
    {
        var d = Directives(Read("docker/egress-proxy/squid.conf"));
        Assert.Contains("via off", d);
        Assert.Contains("forwarded_for delete", d);
        Assert.Contains("read_timeout 30 minutes", d); // above the worker's 20 min inactivity limit
        Assert.Contains("cache deny all", d);
        Assert.DoesNotContain(d, l => Regex.IsMatch(l, @"^(always_direct|never_direct|cache_peer|tcp_outgoing|ssl_bump|http_port\s+\S+\s+intercept)\b"));
        Assert.Single(d, l => l.StartsWith("http_port "));
        Assert.Equal("http_port 3128", d.Single(l => l.StartsWith("http_port ")));
    }

    [Fact]
    public void Allowlist_HoldsOnlyHostNames_AndTheDefaultProvidersAndRegistries()
    {
        var hosts = Entries("docker/egress-proxy/allowlist.txt");
        Assert.All(hosts, h => Assert.Matches(@"^\.?[A-Za-z0-9]([A-Za-z0-9.-]*[A-Za-z0-9])?$", h));
        foreach (var want in new[]
        {
            ".anthropic.com", ".claude.ai", ".claude.com", ".openai.com", ".chatgpt.com",
            "registry.npmjs.org", "api.nuget.org", "globalcdn.nuget.org", "pypi.org", "files.pythonhosted.org",
        })
        {
            Assert.Contains(want, hosts);
        }
        Assert.DoesNotContain(hosts, h => h.Contains('*') || h.Contains('/') || h.Contains(':'));
    }

    [Fact]
    public void LocalModels_AreOnlyTheLlmProxyNames()
    {
        Assert.Equal(new[] { "llama-server", "llm-proxy" }, Entries("docker/egress-proxy/local-models.txt"));
    }

    [Fact]
    public void Compose_ProxyService_IsHardened_AndOnlyItJoinsBothNetworks()
    {
        var compose = Read("docker-compose.yml").Replace("\r", "");
        var svc = Regex.Match(compose, @"(?ms)^  egress-proxy:\n(.*?)(?=^\S|^  [a-z_-]+:\n)").Groups[1].Value;
        Assert.NotEmpty(svc);
        Assert.Contains("container_name: aiboard-egress-proxy", svc);
        Assert.Matches(@"image: ubuntu/squid@sha256:[0-9a-f]{64}", svc);
        Assert.Contains("user: proxy", svc);
        Assert.Contains("read_only: true", svc);
        Assert.Matches(@"cap_drop:\n\s+- ALL", svc);
        Assert.DoesNotContain("cap_add", svc);
        Assert.Contains("no-new-privileges", svc);
        Assert.Contains("restart: unless-stopped", svc);
        Assert.Contains("pids_limit:", svc);
        Assert.Contains("mem_limit:", svc);
        Assert.Matches(@"networks:\n\s+- agents\n\s+- egress", svc);
        // The owner dir is mounted as a directory, read-only.
        Assert.Contains(":/etc/aiboard/egress:ro", svc);

        var nets = Regex.Match(compose, @"(?ms)^networks:\n(.*?)(?=^\S)").Groups[1].Value;
        Assert.Matches(@"agents:\n\s+name: aiboard-agents[^\n]*\n\s+internal: true[^\n]*\n\s+enable_ipv6: false", nets);

        // No other service may join the agents network.
        var others = Regex.Matches(compose, @"(?m)^      - agents$").Count;
        Assert.Equal(1, others);
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "task-board.sln"))) dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("Repo root (task-board.sln) not found.");
    }
}
