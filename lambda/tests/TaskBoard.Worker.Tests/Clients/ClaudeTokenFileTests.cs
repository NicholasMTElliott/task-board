using System.Text;
using TaskBoard.Worker.Clients;

namespace TaskBoard.Worker.Tests.Clients;

/// <summary>
/// Strict parser for the Claude setup-token file. Every test uses its own unique fake token
/// and its own temp directory. No test reads the owner's real token file.
/// </summary>
public class ClaudeTokenFileTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "tokfile-" + Guid.NewGuid().ToString("N"));

    public ClaudeTokenFileTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private static string NewToken() => "sk-test-" + Guid.NewGuid().ToString("N");

    private string Write(string content, bool bom = false)
    {
        var path = Path.Combine(_dir, Guid.NewGuid().ToString("N") + ".env");
        File.WriteAllBytes(path, new UTF8Encoding(bom).GetPreamble().Concat(Encoding.UTF8.GetBytes(content)).ToArray());
        return path;
    }

    [Fact]
    public void Load_MinimalFile_ReturnsToken()
    {
        var token = NewToken();
        Assert.Equal(token, ClaudeTokenFile.Load(Write($"CLAUDE_CODE_OAUTH_TOKEN={token}\n")));
    }

    [Fact]
    public void Load_CommentsBlankLinesBomAndCrlf_ReturnsToken()
    {
        var token = NewToken();
        var content = $"\r\n# the token\r\n\r\nCLAUDE_CODE_OAUTH_TOKEN={token}\r\n\r\n# end\r\n";
        Assert.Equal(token, ClaudeTokenFile.Load(Write(content, bom: true)));
    }

    [Fact]
    public void Load_NoTrailingNewline_ReturnsToken()
    {
        var token = NewToken();
        Assert.Equal(token, ClaudeTokenFile.Load(Write($"CLAUDE_CODE_OAUTH_TOKEN={token}")));
    }

    [Fact]
    public void Load_RegistersTokenForRedaction()
    {
        var token = NewToken();
        ClaudeTokenFile.Load(Write($"CLAUDE_CODE_OAUTH_TOKEN={token}\n"));
        Assert.Equal("a [REDACTED] b", SecretRedactor.Redact($"a {token} b"));
    }

    // Each refusal: the exception names the path, and holds neither the token nor any other file content.
    public static TheoryData<string, string> Refusals() => new()
    {
        { "no token line", "# only a comment\n\n" },
        { "empty file", "" },
        { "two token lines", "CLAUDE_CODE_OAUTH_TOKEN=@@T@@\nCLAUDE_CODE_OAUTH_TOKEN=@@T@@\n" },
        { "extra key", "CLAUDE_CODE_OAUTH_TOKEN=@@T@@\nOTHER_SETTING=zzz-other-content-zzz\n" },
        { "ANTHROPIC_API_KEY", "ANTHROPIC_API_KEY=@@T@@\n" },
        { "ANTHROPIC_AUTH_TOKEN", "ANTHROPIC_AUTH_TOKEN=@@T@@\n" },
        { "ANTHROPIC_BASE_URL", "ANTHROPIC_BASE_URL=http://zzz-other-content-zzz\nCLAUDE_CODE_OAUTH_TOKEN=@@T@@\n" },
        { "key with a leading space", " CLAUDE_CODE_OAUTH_TOKEN=@@T@@\n" },
        { "double quotes", "CLAUDE_CODE_OAUTH_TOKEN=\"@@T@@\"\n" },
        { "single quotes", "CLAUDE_CODE_OAUTH_TOKEN='@@T@@'\n" },
        { "space in value", "CLAUDE_CODE_OAUTH_TOKEN=@@T@@ zzz-other-content-zzz\n" },
        { "trailing space", "CLAUDE_CODE_OAUTH_TOKEN=@@T@@ \n" },
        { "bad characters", "CLAUDE_CODE_OAUTH_TOKEN=@@T@@!@#$\n" },
        { "too short", "CLAUDE_CODE_OAUTH_TOKEN=short-token\n" },
        { "empty value", "CLAUDE_CODE_OAUTH_TOKEN=\n" },
        { "no equals sign", "@@T@@\n" },
        { "too long", "CLAUDE_CODE_OAUTH_TOKEN=@@T@@" + "x" },
    };

    [Theory]
    [MemberData(nameof(Refusals))]
    public void Load_BrokenFile_ThrowsWithPathAndNoContent(string name, string template)
    {
        var token = NewToken();
        var content = template.Replace("@@T@@", name == "too long" ? token + new string('a', 520) : token);
        if (name == "too short") content = template; // the fixed short value
        var path = Write(content);

        var ex = Assert.Throws<ClaudeTokenUnavailableException>(() => ClaudeTokenFile.Load(path));

        Assert.Contains(path, ex.Message);
        Assert.DoesNotContain(token, ex.Message);
        Assert.DoesNotContain("zzz-other-content-zzz", ex.Message);
        Assert.DoesNotContain("short-token", ex.Message);
        Assert.False(ex.Message.Contains("ANTHROPIC_API_KEY") || ex.Message.Contains("ANTHROPIC_AUTH_TOKEN")
            || ex.Message.Contains("ANTHROPIC_BASE_URL"), "the message must not echo a key read from the file");
    }

    [Fact]
    public void Load_FileLargerThan4KB_Throws()
    {
        var token = NewToken();
        var path = Write($"CLAUDE_CODE_OAUTH_TOKEN={token}\n# " + new string('x', 5000) + "\n");

        var ex = Assert.Throws<ClaudeTokenUnavailableException>(() => ClaudeTokenFile.Load(path));

        Assert.Contains(path, ex.Message);
        Assert.DoesNotContain(token, ex.Message);
    }

    [Fact]
    public void Load_InvalidUtf8_Throws()
    {
        var path = Path.Combine(_dir, "bad-utf8.env");
        File.WriteAllBytes(path, [0xC3, 0x28, 0xFF, 0xFE, 0x41]);

        var ex = Assert.Throws<ClaudeTokenUnavailableException>(() => ClaudeTokenFile.Load(path));

        Assert.Contains(path, ex.Message);
    }

    [Fact]
    public void Load_MissingFile_Throws()
    {
        var path = Path.Combine(_dir, "nope.env");
        var ex = Assert.Throws<ClaudeTokenUnavailableException>(() => ClaudeTokenFile.Load(path));
        Assert.Contains(path, ex.Message);
    }

    [Fact]
    public void Load_ExtraCarriageReturn_IsRefused_OnlyOneCrIsStripped()
    {
        var token = NewToken();
        var path = Write($"CLAUDE_CODE_OAUTH_TOKEN={token}\r\r\n");

        var ex = Assert.Throws<ClaudeTokenUnavailableException>(() => ClaudeTokenFile.Load(path));

        Assert.DoesNotContain(token, ex.Message);
    }

    [Fact]
    public void Load_FileGrowingPastTheLimit_IsRefusedAfterReadingAtMost4097Bytes()
    {
        // Exactly 4097 bytes: over the limit by one.
        var path = Path.Combine(_dir, "just-over.env");
        File.WriteAllText(path, "# " + new string('x', 4095));
        Assert.Equal(4097, new FileInfo(path).Length);
        Assert.Throws<ClaudeTokenUnavailableException>(() => ClaudeTokenFile.Load(path));
    }

    [Fact]
    public void DefaultPath_IsTheTestSeam_NeverTheOwnersFile()
    {
        // The test assembly points the default at a file of its own (TestAssemblyInit).
        Assert.Equal(ClaudeTokenFile.DefaultPathOverride, ClaudeTokenFile.DefaultPath());
        Assert.DoesNotContain(Path.Combine(".aiboard", "claude.env"), ClaudeTokenFile.DefaultPath());
    }

    [Fact]
    public void DefaultPath_WithoutTheSeam_UsesTheEnvironmentVariable_ThenTheOwnerFolder()
    {
        var seam = ClaudeTokenFile.DefaultPathOverride;
        var before = Environment.GetEnvironmentVariable(ClaudeTokenFile.PathVariable);
        try
        {
            ClaudeTokenFile.DefaultPathOverride = null;
            Environment.SetEnvironmentVariable(ClaudeTokenFile.PathVariable, Path.Combine(_dir, "elsewhere.env"));
            Assert.Equal(Path.Combine(_dir, "elsewhere.env"), ClaudeTokenFile.DefaultPath());

            Environment.SetEnvironmentVariable(ClaudeTokenFile.PathVariable, null);
            Assert.EndsWith(Path.Combine(".aiboard", "claude.env"), ClaudeTokenFile.DefaultPath());
        }
        finally
        {
            ClaudeTokenFile.DefaultPathOverride = seam;
            Environment.SetEnvironmentVariable(ClaudeTokenFile.PathVariable, before);
        }
    }

    [Fact]
    public void Load_DirectoryAtThePath_Throws()
    {
        var dir = Path.Combine(_dir, "a-directory");
        Directory.CreateDirectory(dir);

        var ex = Assert.Throws<ClaudeTokenUnavailableException>(() => ClaudeTokenFile.Load(dir));

        Assert.Contains(dir, ex.Message);
    }

    [Fact]
    public void Load_LockedFile_Throws()
    {
        if (!OperatingSystem.IsWindows()) return; // file locks are advisory elsewhere
        var path = Write($"CLAUDE_CODE_OAUTH_TOKEN={NewToken()}\n");
        // An exclusive handle makes the read fail with an IOException.
        using var held = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        Assert.Throws<ClaudeTokenUnavailableException>(() => ClaudeTokenFile.Load(path));
    }

    [Fact]
    public void SweepRunSecrets_DeletesOldDirsOnly()
    {
        var root = Path.Combine(_dir, "run-secrets");
        var old = Path.Combine(root, "old");
        var fresh = Path.Combine(root, "fresh");
        Directory.CreateDirectory(old);
        Directory.CreateDirectory(fresh);
        Directory.SetCreationTimeUtc(old, DateTime.UtcNow.AddHours(-3));

        ClaudeTokenFile.SweepRunSecrets(TimeSpan.FromHours(1), root);

        Assert.False(Directory.Exists(old));
        Assert.True(Directory.Exists(fresh));
    }
}
