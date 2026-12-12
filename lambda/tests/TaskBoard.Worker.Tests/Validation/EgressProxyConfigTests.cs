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
            "http_access allow !CONNECT model_port localmodels POST messages",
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
            Assert.Contains(type, new[] { "dstdomain", "port", "method", "src", "urlpath_regex" });
        }
        // Local models (the owner's llm-proxy also serves GPU control and logs): only POST /v1/messages, query allowed (A8).
        var normal = acls.Select(a => Regex.Replace(a, @"\s+", " ")).ToArray();
        Assert.Contains("acl POST method POST", normal);
        Assert.Contains(@"acl messages urlpath_regex ^/v1/messages(\?|$)", normal);
        Assert.Single(acls, a => a.Contains(" urlpath_regex "));
        // The only src ACL is the healthcheck (loopback), used to keep it out of the access log.
        Assert.Single(acls, a => Regex.IsMatch(a, @"^acl \S+\s+src "));
        Assert.Contains(acls, a => Regex.IsMatch(a, @"^acl healthcheck\s+src 127\.0\.0\.1$"));
        Assert.All(acls.Where(a => a.Contains(" dstdomain ")), a => Assert.DoesNotContain("/etc/squid/", a));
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
        Assert.Contains("pinger_enable off", d);
        Assert.Contains("logfile_rotate 5", d);
        var accessLog = d.Single(l => l.StartsWith("access_log "));
        Assert.EndsWith("!healthcheck", accessLog); // healthcheck traffic is not logged
        Assert.DoesNotContain(d, l => Regex.IsMatch(l, @"^(always_direct|never_direct|cache_peer|tcp_outgoing|ssl_bump|http_port\s+\S+\s+intercept)\b"));
        Assert.Single(d, l => l.StartsWith("http_port "));
        Assert.Equal("http_port 3128", d.Single(l => l.StartsWith("http_port ")));
    }

    [Fact]
    public void Allowlist_HoldsOnlyHostNames_AndTheDefaultProvidersAndRegistries()
    {
        var hosts = Entries("docker/egress-proxy/allowlist.txt");
        Assert.All(hosts, h => Assert.Null(HostLineProblem(h)));
        // The exact shipped list: widening it is a decision, so it must be a visible change here.
        // Anthropic is absent on purpose: Claude goes through the model gateway (P3-b, D24).
        Assert.Equal(new[]
        {
            ".openai.com", ".chatgpt.com",
            "registry.npmjs.org", "api.nuget.org", "globalcdn.nuget.org", "pypi.org", "files.pythonhosted.org",
        }, hosts);
        Assert.DoesNotContain(hosts, h => h.Contains("anthropic") || h.Contains("claude"));
    }

    [Fact]
    public void PolicyVersion_IsOneInteger_AndTheCheckRequiresIt()
    {
        var text = Read("docker/egress-proxy/policy-version").Trim();
        Assert.Matches(@"^\d+$", text);
        // The worker compares what the running proxy reports with this constant (EgressCheck.RequiredPolicyVersion).
        Assert.Equal(TaskBoard.Worker.Clients.EgressCheck.RequiredPolicyVersion, int.Parse(text));
    }

    [Theory]
    [InlineData("anthropic.com")]
    [InlineData("api.anthropic.com")]
    [InlineData(".claude.ai")]
    [InlineData("claude.com")]
    [InlineData("statsig.anthropic.com")]
    public void Script_RefusesAnthropicHostsInTheOwnerFile(string host)
    {
        var script = Read("scripts/egress-proxy.ps1");
        Assert.Contains("'anthropic.com', 'claude.ai', 'claude.com'", script);
        Assert.Contains("Claude goes through the model gateway (P3-b)", script);
        // Mirror of the script rule: equal to the domain or a subdomain of it.
        var bare = host.TrimStart('.').ToLowerInvariant();
        Assert.Contains(new[] { "anthropic.com", "claude.ai", "claude.com" }, d => bare == d || bare.EndsWith("." + d));
    }

    // Mirror of Get-HostLineProblem in scripts/egress-proxy.ps1 (the owner file rule).
    private static readonly string[] SuffixSlds = ["co", "com", "org", "net", "gov", "edu", "ac", "or", "ne", "go", "ltd", "plc", "sch"];

    private static string? HostLineProblem(string line)
    {
        var t = line.Trim();
        if (t.StartsWith("..")) return "dots";
        var labels = t.TrimStart('.').Split('.');
        if (labels.Length < 2) return "one label";
        if (labels.Any(l => !Regex.IsMatch(l, @"^[A-Za-z0-9]([A-Za-z0-9-]*[A-Za-z0-9])?$"))) return "bad label";
        if (!Regex.IsMatch(labels[^1], @"^[A-Za-z]{2,}$")) return "numeric tld";
        if (labels.Length == 2 && labels[^1].Length == 2 && SuffixSlds.Contains(labels[0].ToLowerInvariant())) return "public suffix";
        return null;
    }

    [Theory]
    [InlineData("example.com", true)]
    [InlineData(".example.com", true)]
    [InlineData("api.anthropic.com", true)]
    [InlineData("sub.example.co.uk", true)]
    [InlineData("com", false)]
    [InlineData(".com", false)]
    [InlineData("co.uk", false)]
    [InlineData(".co.uk", false)]
    [InlineData("1.2.3.4", false)]
    [InlineData("10.0.0.1", false)]
    [InlineData("2001:db8::1", false)]
    [InlineData("[::1]", false)]
    [InlineData("example.com:8080", false)]
    [InlineData("*.example.com", false)]
    [InlineData("exa_mple.com", false)]
    [InlineData("a.1", false)]
    [InlineData("..example.com", false)]
    public void OwnerHostRule_AcceptsHostNamesOnly(string line, bool ok)
    {
        Assert.Equal(ok, HostLineProblem(line) is null);
    }

    [Fact]
    public void Script_StillCarriesTheSameRule()
    {
        var script = Read("scripts/egress-proxy.ps1");
        Assert.Contains("^[A-Za-z]{2,}$", script);
        Assert.Contains("'co', 'com', 'org', 'net', 'gov', 'edu', 'ac', 'or', 'ne', 'go', 'ltd', 'plc', 'sch'", script);
        Assert.Contains("squid -k parse", script);
        Assert.Contains("--profile agents", script);
        // P3-b: policy version, gateway start only when claude.env exists, key rotation.
        Assert.Contains("policy-version", script);
        Assert.Contains("squid -k reconfigure", script);
        Assert.Contains("rotate-key", script);
        Assert.Contains("the model gateway is not started", script);
        Assert.Contains("--force-recreate", script);
        // M1: the script reads and writes the applied version in /run, never the bind-mounted file.
        Assert.Contains("cat /run/aiboard-policy-applied", script);
        Assert.Contains("cp /etc/aiboard/proxy/policy-version /run/aiboard-policy-applied", script);
        Assert.DoesNotContain("cat /etc/aiboard/proxy/policy-version", script);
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
        // Profile: a bare `docker compose up -d` (and board.ps1, which names its services) never touches the proxy.
        Assert.Matches(@"profiles: \[""agents""\]", svc);
        // The config directory is mounted as a whole (single-file binds go stale); squid reads it from there.
        Assert.Contains("./docker/egress-proxy:/etc/aiboard/proxy:ro", svc);
        Assert.DoesNotMatch(@"egress-proxy/[a-z.-]+\.(conf|txt):", svc);
        Assert.Contains("\"-f\", \"/etc/aiboard/proxy/squid.conf\"", svc);
        // The applied policy version is copied off the mount at start (M1), then squid takes over as PID 1.
        Assert.Contains("cp /etc/aiboard/proxy/policy-version /run/aiboard-policy-applied && exec /usr/sbin/squid", svc);
        Assert.Contains("pids_limit:", svc);
        Assert.Contains("mem_limit:", svc);
        Assert.Matches(@"networks:\n\s+<<: \*slots\n\s+agents: \{\}\n\s+egress: \{\}", svc);
        // The owner dir is mounted as a directory, read-only.
        Assert.Contains(":/etc/aiboard/egress:ro", svc);

        var nets = Regex.Match(compose, @"(?ms)^networks:\n(.*?)(?=^\S)").Groups[1].Value;
        Assert.Matches(@"agents:\n\s+name: aiboard-agents[^\n]*\n\s+internal: true[^\n]*\n\s+enable_ipv6: false", nets);

        // No other service may join the agents network: the proxy, the model gateway and the tool gateway (P3-3), nothing else.
        var others = Regex.Matches(compose, @"(?m)^      agents: \{\}$").Count;
        Assert.Equal(3, others);
        var toolGw = Regex.Match(compose, @"(?ms)^  tool-gw:\n(.*?)(?=^\S|^  [a-z_-]+:\n)").Groups[1].Value;
        Assert.Matches(@"networks:\n\s+<<: \*slots\n\s+agents: \{\}\n\s+tools: \{\}", toolGw);
        // The reader and SearXNG are never on the agents network or a slot.
        foreach (var name in new[] { "web-reader", "searxng" })
        {
            var s = Regex.Match(compose, $@"(?ms)^  {name}:\n(.*?)(?=^\S|^  [a-z_-]+:\n)").Groups[1].Value;
            Assert.DoesNotMatch(@"(?m)^      agents: \{\}$", s);
            Assert.DoesNotContain("*slots", s);
        }
    }

    [Fact]
    public void Compose_SlotNetworks_AreSixteenInternalNetworksOnTheirOwnSubnet_OnlyTheThreeServicesJoinThem()
    {
        var compose = Read("docker-compose.yml").Replace("\r", "");
        var nets = Regex.Match(compose, @"(?ms)^networks:\n(.*?)(?=^\S)").Groups[1].Value;

        var expected = TaskBoard.Worker.Clients.NetworkSlots.DefaultSlotNames();
        Assert.Equal(16, expected.Count);
        for (var i = 0; i < expected.Count; i++)
        {
            var key = $"slot{i + 1:00}";
            var line = Regex.Match(nets, $@"(?m)^  {key}: (\{{.*\}})$").Groups[1].Value;
            Assert.NotEmpty(line);
            Assert.Contains($"name: {expected[i]},", line);                  // the names the worker leases
            Assert.Contains("internal: true", line);
            Assert.Contains("enable_ipv6: false", line);
            Assert.Contains($"subnet: 10.213.0.{i * 16}/28", line);          // 16 x /28 of 10.213.0.0/24, none from Docker's pool
        }

        // The anchor lists the same sixteen, and only egress-proxy, model-gw and tool-gw use it.
        var anchor = Regex.Match(compose, @"(?ms)^x-slots: &slots\n(.*?)(?=^\S)").Groups[1].Value;
        Assert.Equal(16, Regex.Matches(anchor, @"(?m)^  slot\d\d: \{\}$").Count);
        Assert.Equal(3, Regex.Matches(compose, @"<<: \*slots").Count);
        foreach (var name in new[] { "egress-proxy", "model-gw", "tool-gw" })
        {
            var s = Regex.Match(compose, $@"(?ms)^  {name}:\n(.*?)(?=^\S|^  [a-z_-]+:\n)").Groups[1].Value;
            Assert.Contains("<<: *slots", s);
        }
    }

    [Fact]
    public void Compose_ModelGateway_IsHardened_ProductionOnly_AndHoldsTheOnlyClaudeSecret()
    {
        var compose = Read("docker-compose.yml").Replace("\r", "");
        var svc = Regex.Match(compose, @"(?ms)^  model-gw:\n(.*?)(?=^\S|^  [a-z_-]+:\n)").Groups[1].Value;
        Assert.NotEmpty(svc);
        Assert.Contains("container_name: aiboard-model-gw", svc);
        Assert.Contains("image: aiboard-model-gw:local", svc);
        Assert.Matches(@"profiles: \[""agents""\]", svc);
        Assert.Contains("read_only: true", svc);
        Assert.Matches(@"cap_drop:\n\s+- ALL", svc);
        Assert.DoesNotContain("cap_add", svc);
        Assert.Contains("no-new-privileges", svc);
        Assert.Contains("pids_limit:", svc);
        Assert.Contains("mem_limit: 768m", svc);
        Assert.Contains("ASPNETCORE_ENVIRONMENT: Production", svc);
        Assert.Matches(@"max-size: ""10m""", svc);
        Assert.Matches(@"networks:\n\s+<<: \*slots\n\s+agents: \{\}\n\s+egress: \{\}", svc);
        Assert.Matches(@"secrets:\n\s+- claude_token\n\s+- model_gw_key", svc);
        // Nothing but secrets is mounted: no host path, no Docker socket, no published port.
        Assert.DoesNotContain("volumes:", svc);
        Assert.DoesNotContain("ports:", svc);
        Assert.DoesNotContain("docker.sock", svc);

        // The Claude token is a secret of this service only.
        var users = Regex.Matches(compose, @"(?m)^      - claude_token$").Count;
        Assert.Equal(1, users);
        Assert.Contains("AIBOARD_CLAUDE_TOKEN_FILE", compose);
        Assert.Contains("AIBOARD_MODEL_GW_KEY_FILE", compose);
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "task-board.sln"))) dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("Repo root (task-board.sln) not found.");
    }
}
