using TaskBoard.Worker.Clients;

namespace TaskBoard.Worker.Tests.Clients;

public class AgentRunProfileTests
{
    private sealed class Opts : DockerAgentOptionsBase;

    private static string[] Flags(AgentKind kind, Opts? o = null) => AgentRunProfile.Build(o ?? new Opts(), kind, "aiboard-slot-07").ToArray();

    [Fact]
    public void Build_LabelsTheContainerWithTheWorker_OnlyWhenTheProcessHasOne()
    {
        Assert.DoesNotContain("--label", Flags(AgentKind.Claude));
        var id = Guid.NewGuid();
        AgentRunProfile.WorkerId = id;
        try
        {
            var flags = Flags(AgentKind.Claude);
            Assert.Equal($"aiboard.worker={id}", flags[Array.IndexOf(flags, "--label") + 1]);
        }
        finally { AgentRunProfile.WorkerId = null; }
    }

    [Fact]
    public void Build_RequiresANetwork_ThereIsNoDefault()
    {
        Assert.Throws<ArgumentException>(() => AgentRunProfile.Build(new Opts(), AgentKind.Claude, ""));
        Assert.Throws<ArgumentException>(() => AgentRunProfile.Build(new Opts(), AgentKind.Claude, "  "));
    }

    [Theory]
    [InlineData(AgentKind.Claude)]
    [InlineData(AgentKind.ClaudeQwen)]
    [InlineData(AgentKind.Codex)]
    public void Profile_HasTheHardeningFlags_ForEveryKind(AgentKind kind)
    {
        var f = Flags(kind);

        Assert.Equal("aiboard-slot-07", f[Array.IndexOf(f, "--network") + 1]);
        Assert.Equal("192.0.2.1", f[Array.IndexOf(f, "--dns") + 1]);
        Assert.Equal("ALL", f[Array.IndexOf(f, "--cap-drop") + 1]);
        Assert.Equal("no-new-privileges", f[Array.IndexOf(f, "--security-opt") + 1]);
        Assert.Contains("--read-only", f);
        Assert.Contains("/tmp:rw,exec,nosuid,nodev,size=512m", f);
        Assert.Contains("/home/agent:rw,exec,nosuid,nodev,size=1g,uid=1000,gid=1000", f);
        Assert.Equal("1024", f[Array.IndexOf(f, "--pids-limit") + 1]);
        Assert.Equal("6g", f[Array.IndexOf(f, "--memory") + 1]);
        Assert.Equal("2", f[Array.IndexOf(f, "--cpus") + 1]);
        foreach (var name in new[] { "HTTPS_PROXY", "HTTP_PROXY", "https_proxy", "http_proxy" })
            Assert.Contains($"{name}=http://egress-proxy:3128", f);
        // Claude also bypasses the proxy for the model gateway (P3-b); the other kinds do not know it.
        var noProxy = kind == AgentKind.Claude ? "localhost,127.0.0.1,model-gw" : "localhost,127.0.0.1";
        Assert.Contains($"NO_PROXY={noProxy}", f);
        Assert.Contains($"no_proxy={noProxy}", f);
        Assert.DoesNotContain("host", f);
        Assert.DoesNotContain("--privileged", f);
        Assert.DoesNotContain("--cap-add", f);
        Assert.DoesNotContain("--group-add", f);
        Assert.DoesNotContain(f, a => a.Contains("docker.sock"));
    }

    [Fact]
    public void ModelGateway_NamesAreTheComposeNames()
    {
        Assert.Equal("aiboard-model-gw", AgentRunProfile.ModelGatewayContainer);
        Assert.Equal("model-gw", AgentRunProfile.ModelGatewayHost);
        Assert.Equal($"http://{AgentRunProfile.ModelGatewayHost}:8080", ModelGatewayOptions.DefaultUrl);
    }

    [Theory]
    [InlineData("AIBOARD_CLAUDE_TOKEN_FILE")]
    [InlineData("AIBOARD_MODEL_GW_KEY_FILE")]
    [InlineData("AIBOARD_TOOLS_KEY_FILE")]
    [InlineData("AIBOARD_WEB_READER_KEY_FILE")]
    public void MountProblem_RefusesTheFolderOfAnOwnerSecretFile_WhenItsVariableMovesItOutsideAiboard(string variable)
    {
        var before = Environment.GetEnvironmentVariable(variable);
        var folder = Path.Combine(Path.GetTempPath(), "elsewhere-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            Environment.SetEnvironmentVariable(variable, Path.Combine(folder, "secret.file"));

            var problem = AgentRunProfile.MountProblem(folder, "/x", readOnly: true, userProfile: Path.Combine(Path.GetTempPath(), "some-profile"));

            Assert.NotNull(problem);
            Assert.Contains("owner secret file", problem);
        }
        finally { Environment.SetEnvironmentVariable(variable, before); }
    }

    [Fact]
    public void Codex_GetsTheExtraCodexTmpfs_OthersDoNot()
    {
        Assert.Contains("/home/agent/.codex:rw,nosuid,nodev,size=64m,uid=1000,gid=1000", Flags(AgentKind.Codex));
        // ~/.claude is a tmpfs owned by the agent for both Claude kinds (a bind-mounted host folder fails with EACCES on Linux); Codex has none.
        Assert.Contains("/home/agent/.claude:rw,nosuid,nodev,size=64m,uid=1000,gid=1000", Flags(AgentKind.Claude));
        Assert.Contains("/home/agent/.claude:rw,nosuid,nodev,size=64m,uid=1000,gid=1000", Flags(AgentKind.ClaudeQwen));
        Assert.DoesNotContain(Flags(AgentKind.Codex), a => a.Contains(".claude"));
        Assert.DoesNotContain(Flags(AgentKind.Claude), a => a.Contains(".codex"));
        Assert.DoesNotContain(Flags(AgentKind.ClaudeQwen), a => a.Contains(".codex"));
    }

    [Fact]
    public void OnlyTheClaudeKind_SetsNonessentialTrafficOff()
    {
        Assert.Contains("CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC=1", Flags(AgentKind.Claude));
        Assert.DoesNotContain("CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC=1", Flags(AgentKind.ClaudeQwen));
        Assert.DoesNotContain("CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC=1", Flags(AgentKind.Codex));
    }

    [Fact]
    public void ConfiguredLimitsAndSizes_FlowIntoTheFlags()
    {
        var f = Flags(AgentKind.Claude, new Opts { MemoryLimit = "12g", CpuLimit = "3.5", PidsLimit = 300, TmpSize = "64m", HomeSize = "2g" });

        Assert.Equal("12g", f[Array.IndexOf(f, "--memory") + 1]);
        Assert.Equal("3.5", f[Array.IndexOf(f, "--cpus") + 1]);
        Assert.Equal("300", f[Array.IndexOf(f, "--pids-limit") + 1]);
        Assert.Contains("/tmp:rw,exec,nosuid,nodev,size=64m", f);
        Assert.Contains("/home/agent:rw,exec,nosuid,nodev,size=2g,uid=1000,gid=1000", f);
    }

    [Theory]
    [InlineData("1001:1002", 1001, 1002)]
    [InlineData("1001", 1001, 1001)]
    [InlineData("agent", 1000, 1000)]
    [InlineData("", 1000, 1000)]
    public void Ids_ComeFromANumericContainerUser_ElseTheConfiguredAgentIds(string user, int uid, int gid)
    {
        Assert.Equal((uid, gid), AgentRunProfile.ResolveIds(new Opts { ContainerUser = user }));
    }

    [Fact]
    public void AgentUidAndGid_AreUsedWhenNoNumericUser()
    {
        var f = Flags(AgentKind.Claude, new Opts { AgentUid = 2000, AgentGid = 2001 });
        Assert.Contains("/home/agent:rw,exec,nosuid,nodev,size=1g,uid=2000,gid=2001", f);
    }

    [Theory]
    [InlineData("MemoryLimit", "")]
    [InlineData("MemoryLimit", "0")]
    [InlineData("MemoryLimit", "  ")]
    [InlineData("CpuLimit", "0")]
    [InlineData("CpuLimit", "0.0")]
    [InlineData("CpuLimit", "")]
    public void BlankOrZeroLimits_Throw(string name, string value)
    {
        var o = new Opts();
        if (name == "MemoryLimit") o.MemoryLimit = value; else o.CpuLimit = value;
        Assert.Throws<InvalidOperationException>(() => AgentRunProfile.Build(o, AgentKind.Claude, "aiboard-slot-07"));
    }

    [Fact]
    public void VolumeInitFlags_AreMinimal()
    {
        var f = AgentRunProfile.VolumeInitFlags().ToArray();

        Assert.Equal("none", f[Array.IndexOf(f, "--network") + 1]);
        Assert.Equal(new[] { "CHOWN", "DAC_OVERRIDE", "FOWNER" },
            f.Select((a, i) => (a, i)).Where(x => x.a == "--cap-add").Select(x => f[x.i + 1]).ToArray());
        Assert.Contains("--read-only", f);
        Assert.Equal("64", f[Array.IndexOf(f, "--pids-limit") + 1]);
        Assert.Equal("256m", f[Array.IndexOf(f, "--memory") + 1]);
        Assert.Equal("no-new-privileges", f[Array.IndexOf(f, "--security-opt") + 1]);
    }

    // ── operator mounts ──────────────────────────────────────────────────────

    private const string Profile = "/home/dev";

    [Theory]
    [InlineData("/srv/ref", "/ref", true, false)]
    [InlineData("/srv/ref", "/ref", false, true)]                    // not read-only
    [InlineData("/var/run/docker.sock", "/x", true, true)]
    [InlineData("/var/run", "/x", true, true)]
    [InlineData("/var/run/", "/x", true, true)]
    [InlineData("/var/run/something", "/x", true, true)]
    [InlineData("/run", "/x", true, true)]
    [InlineData("/run/user/1000/docker.sock", "/x", true, true)]
    [InlineData("/var", "/x", true, true)]                           // contains /var/run
    [InlineData("/", "/x", true, true)]                              // contains everything
    [InlineData("/srv/docker.sock.raw", "/x", true, true)]
    [InlineData("\\\\.\\pipe\\docker_engine", "/x", true, true)]
    [InlineData("//./pipe/docker_engine", "/x", true, true)]
    [InlineData("/srv/ref", "/var/run/docker.sock", true, true)]     // container side names the socket
    [InlineData("/home/dev/.aiboard", "/x", true, true)]
    [InlineData("/home/dev/.aiboard/egress", "/x", true, true)]
    [InlineData("/home/dev/.claude", "/x", true, true)]
    [InlineData("/home/dev/.codex/auth.json", "/x", true, true)]
    [InlineData("/home/dev/.ssh", "/x", true, true)]
    [InlineData("/home/dev", "/x", true, true)]                      // contains the secret dirs
    [InlineData("/home", "/x", true, true)]
    [InlineData("/home/dev/projects", "/x", true, false)]
    [InlineData("/home/dev/.sshfoo", "/x", true, false)]             // not the .ssh directory
    [InlineData("/runner/work", "/x", true, false)]                  // not /run
    public void MountProblem_Rules(string host, string container, bool readOnly, bool refused)
    {
        Assert.Equal(refused, AgentRunProfile.MountProblem(host, container, readOnly, Profile) is not null);
    }

    [Theory]
    [InlineData("relative/dir")]
    [InlineData("./x")]
    [InlineData("myvolume")]               // a Docker named volume is not a path
    [InlineData("my_vol.1")]
    [InlineData("C:data")]                 // drive-relative
    public void MountProblem_RefusesNonAbsoluteAndNamedVolumes(string host)
    {
        Assert.NotNull(AgentRunProfile.MountProblem(host, "/x", true, Profile));
    }

    [Theory]
    [InlineData("/srv/../var/run")]
    [InlineData("/srv/ref/..")]
    [InlineData("/srv/ref/../ref")]        // refused even when harmless: no '..' at all
    [InlineData("C:\\work\\..\\Users")]
    [InlineData("/srv/.. /x")]
    [InlineData("/srv/.../x")]
    public void MountProblem_RefusesDotDotSegments(string host)
    {
        var problem = AgentRunProfile.MountProblem(host, "/x", true, Profile);
        Assert.NotNull(problem);
        Assert.Contains("..", problem);
    }

    private const string WinProfile = "C:\\Users\\dev";

    [Theory]
    [InlineData("/c/Users/dev/.aiboard", true)]
    [InlineData("//c/Users/dev/.ssh", true)]
    [InlineData("/mnt/c/Users/dev/.codex", true)]
    [InlineData("/host_mnt/c/Users/dev/.claude", true)]
    [InlineData("/host_mnt/C/Users/DEV/.Claude/x", true)]
    [InlineData("\\\\?\\C:\\Users\\dev\\.aiboard", true)]
    [InlineData("\\\\?\\c:\\users\\dev\\.ssh\\id_rsa", true)]
    [InlineData("c:\\USERS\\Dev\\.SSH", true)]
    [InlineData("C:/Users/dev/.ssh. /key", true)]            // trailing dot and space on a segment
    [InlineData("C:\\Users\\dev\\.aiboard..", true)]
    [InlineData("C:\\Users\\dev\\.ssh \\x", true)]
    [InlineData("/c/Users/dev", true)]                       // contains the secret dirs
    [InlineData("/mnt/c/Users", true)]
    [InlineData("C:\\", true)]
    [InlineData("/c", true)]
    [InlineData("/c/Users/dev/projects", false)]
    [InlineData("/mnt/c/Users/dev/.sshfoo", false)]
    [InlineData("C:\\work\\ref", false)]
    [InlineData("\\\\?\\C:\\work\\ref", false)]
    public void MountProblem_FoldsWindowsAndWslSpellingsBeforeComparing(string host, bool refused)
    {
        Assert.Equal(refused, AgentRunProfile.MountProblem(host, "/x", true, WinProfile) is not null);
    }

    [Theory]
    [InlineData("/var/lib/docker", true)]
    [InlineData("/var/lib/docker/volumes/x/_data", true)]
    [InlineData("/var/lib", true)]
    [InlineData("/var/lib/dockerfoo", false)]
    public void MountProblem_RefusesTheDockerDataDirectory(string host, bool refused)
    {
        Assert.Equal(refused, AgentRunProfile.MountProblem(host, "/x", true, Profile) is not null);
    }

    [Fact]
    public void MountProblem_FollowsLinksAndJunctions_WhenThePathExists()
    {
        var root = Path.Combine(Path.GetTempPath(), "aiboard-link-" + Guid.NewGuid().ToString("N")[..8]);
        var profile = Path.Combine(root, "profile");
        var secret = Path.Combine(profile, ".ssh");
        var link = Path.Combine(root, "innocent");
        Directory.CreateDirectory(secret);
        try
        {
            try { Directory.CreateSymbolicLink(link, secret); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
            {
                return; // creating links needs a privilege this machine does not give the test user
            }

            Assert.NotNull(AgentRunProfile.MountProblem(link, "/x", true, profile));
            Assert.NotNull(AgentRunProfile.MountProblem(Path.Combine(link, "key"), "/x", true, profile));
            Assert.Null(AgentRunProfile.MountProblem(Path.Combine(root, "other"), "/x", true, profile));
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public void MountProblem_IsCaseInsensitive_ForProfileDirs()
    {
        Assert.NotNull(AgentRunProfile.MountProblem("C:\\Users\\Dev\\.AIBOARD\\x", "/x", true, "C:\\Users\\dev"));
    }
}
