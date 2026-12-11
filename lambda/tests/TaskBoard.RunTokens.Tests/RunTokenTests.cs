using System.Security.Cryptography;
using TaskBoard.RunTokens;

namespace TaskBoard.RunTokens.Tests;

public class RunTokenTests
{
    private static readonly byte[] Key = RandomNumberGenerator.GetBytes(32);
    private static readonly DateTimeOffset Now = new(2026, 12, 11, 12, 0, 0, TimeSpan.Zero);

    private static RunClaims Claims(string aud = RunClaims.ModelAudience, int minutes = 30) =>
        new(aud, "aiboard-run-demo-42-abcd1234", 42, "demo", "claude", Now.AddMinutes(minutes));

    [Fact]
    public void RoundTrip_ReturnsTheClaims()
    {
        var token = RunToken.Issue(Key, Claims());
        var v = RunToken.Verify(Key, token, RunClaims.ModelAudience, Now);
        Assert.True(v.Ok);
        Assert.Equal(Claims(), v.Claims);
        Assert.StartsWith("aiboard1.", token);
    }

    [Fact]
    public void WrongKey_IsRefused()
    {
        var token = RunToken.Issue(Key, Claims());
        var v = RunToken.Verify(RandomNumberGenerator.GetBytes(32), token, RunClaims.ModelAudience, Now);
        Assert.False(v.Ok);
        Assert.Equal(RunToken.BadSignature, v.Reason);
    }

    [Fact]
    public void Expired_IsRefused_AtAndAfterExp()
    {
        var token = RunToken.Issue(Key, Claims());
        Assert.Equal(RunToken.Expired, RunToken.Verify(Key, token, RunClaims.ModelAudience, Now.AddMinutes(30)).Reason);
        Assert.Equal(RunToken.Expired, RunToken.Verify(Key, token, RunClaims.ModelAudience, Now.AddHours(2)).Reason);
        Assert.True(RunToken.Verify(Key, token, RunClaims.ModelAudience, Now.AddMinutes(30).AddSeconds(-1)).Ok);
    }

    [Fact]
    public void ToolsToken_IsUselessAtTheModelGateway_AndTheReverse()
    {
        var tools = RunToken.Issue(Key, Claims(RunClaims.ToolsAudience));
        var model = RunToken.Issue(Key, Claims(RunClaims.ModelAudience));
        Assert.Equal(RunToken.WrongAudience, RunToken.Verify(Key, tools, RunClaims.ModelAudience, Now).Reason);
        Assert.Equal(RunToken.WrongAudience, RunToken.Verify(Key, model, RunClaims.ToolsAudience, Now).Reason);
    }

    [Fact]
    public void TamperedPayload_IsRefused()
    {
        var parts = RunToken.Issue(Key, Claims()).Split('.');
        var other = RunToken.Issue(Key, Claims() with { Card = 43 }).Split('.');
        var forged = $"{parts[0]}.{other[1]}.{parts[2]}";
        Assert.Equal(RunToken.BadSignature, RunToken.Verify(Key, forged, RunClaims.ModelAudience, Now).Reason);
    }

    [Fact]
    public void TamperedMac_IsRefused()
    {
        var parts = RunToken.Issue(Key, Claims()).Split('.');
        var mac = parts[2];
        var flipped = (mac[0] == 'A' ? 'B' : 'A') + mac[1..];
        Assert.False(RunToken.Verify(Key, $"{parts[0]}.{parts[1]}.{flipped}", RunClaims.ModelAudience, Now).Ok);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("garbage")]
    [InlineData("aiboard1.only")]
    [InlineData("aiboard1..")]
    [InlineData("aiboard2.AAAA.AAAA")]
    [InlineData("aiboard1.AAAA.AAAA.AAAA")]
    [InlineData("aiboard1.AAAA.!!!!")]
    public void Malformed_IsRefused(string? token)
    {
        var v = RunToken.Verify(Key, token, RunClaims.ModelAudience, Now);
        Assert.False(v.Ok);
    }

    [Fact]
    public void SignedGarbagePayload_IsRefusedAsBadClaims()
    {
        // A payload that is validly signed but not a claims object.
        var payload = System.Buffers.Text.Base64Url.EncodeToString("[1,2]"u8);
        var mac = System.Buffers.Text.Base64Url.EncodeToString(
            HMACSHA256.HashData(Key, System.Text.Encoding.ASCII.GetBytes("aiboard1." + payload)));
        var v = RunToken.Verify(Key, $"aiboard1.{payload}.{mac}", RunClaims.ModelAudience, Now);
        Assert.Equal(RunToken.BadClaims, v.Reason);
    }

    [Fact]
    public void ShortKey_IsRejected() =>
        Assert.Throws<ArgumentException>(() => RunToken.Issue(new byte[16], Claims()));
}

public sealed class OwnerFileTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("aiboard-runtokens-").FullName;

    public void Dispose() { try { Directory.Delete(_dir, true); } catch { /* best effort */ } }

    private string Write(string name, byte[] bytes)
    {
        var p = Path.Combine(_dir, name);
        File.WriteAllBytes(p, bytes);
        return p;
    }

    private string Write(string name, string text) => Write(name, new System.Text.UTF8Encoding(false).GetBytes(text));

    private const string Good = "abcdefghijklmnopqrst-_.0123456789";

    [Fact]
    public void Claude_GoodFile_ReturnsValue_WithCommentsAndCrLf()
    {
        var p = Write("c.env", $"# note\r\n\r\nCLAUDE_CODE_OAUTH_TOKEN={Good}\r\n");
        Assert.Equal(Good, ClaudeEnvFile.Read(p));
    }

    [Fact]
    public void Claude_Bom_IsStripped()
    {
        var p = Write("c.env", [.. new byte[] { 0xEF, 0xBB, 0xBF }, .. System.Text.Encoding.ASCII.GetBytes($"CLAUDE_CODE_OAUTH_TOKEN={Good}")]);
        Assert.Equal(Good, ClaudeEnvFile.Read(p));
    }

    [Theory]
    [InlineData("OTHER=abcdefghijklmnopqrstuvwxyz", "key other than")]
    [InlineData("CLAUDE_CODE_OAUTH_TOKEN=short", "20 to 512")]
    [InlineData("CLAUDE_CODE_OAUTH_TOKEN=\"abcdefghijklmnopqrstuvwxyz\"", "20 to 512")]
    [InlineData("CLAUDE_CODE_OAUTH_TOKEN abcdefghijklmnopqrstuvwxyz", "not in the form")]
    [InlineData("", "no CLAUDE_CODE_OAUTH_TOKEN")]
    [InlineData("CLAUDE_CODE_OAUTH_TOKEN=abcdefghijklmnopqrstuvwxyz\nCLAUDE_CODE_OAUTH_TOKEN=abcdefghijklmnopqrstuvwxyz", "second setting")]
    public void Claude_BadFile_NamesPathAndRule_NotContent(string content, string rule)
    {
        var p = Write("c.env", content);
        var ex = Assert.Throws<OwnerFileException>(() => ClaudeEnvFile.Read(p));
        Assert.Contains(p, ex.Message);
        Assert.Contains(rule, ex.Message);
        Assert.DoesNotContain("abcdefghijklmnopqrstuvwxyz", ex.Message);
        Assert.False(ex.Missing);
    }

    [Fact]
    public void Claude_Missing_IsFlagged_AndDirectoryAndOversizeAreRefused()
    {
        Assert.True(Assert.Throws<OwnerFileException>(() => ClaudeEnvFile.Read(Path.Combine(_dir, "nope"))).Missing);
        Assert.Contains("directory", Assert.Throws<OwnerFileException>(() => ClaudeEnvFile.Read(_dir)).Message);
        var big = Write("big.env", new string('#', 5000));
        Assert.Contains("larger", Assert.Throws<OwnerFileException>(() => ClaudeEnvFile.Read(big)).Message);
        var bad = Write("bad.env", [0xFF, 0xFE, 0x00]);
        Assert.Contains("UTF-8", Assert.Throws<OwnerFileException>(() => ClaudeEnvFile.Read(bad)).Message);
    }

    [Fact]
    public void Key_GeneratedKey_RoundTripsThroughAFile()
    {
        var text = RunTokenKeyFile.Generate();
        Assert.Equal(43, text.Length);
        var key = RunTokenKeyFile.Read(Write("k", text));
        Assert.Equal(32, key.Length);
    }

    [Theory]
    [InlineData("short")]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA\n")]   // 43 + LF
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]     // 44
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=")]      // padding char
    [InlineData("")]
    public void Key_BadFile_IsRefused(string content)
    {
        var p = Write("k", content);
        var ex = Assert.Throws<OwnerFileException>(() => RunTokenKeyFile.Read(p));
        Assert.Contains(p, ex.Message);
    }

    [Fact]
    public void Key_Bom_IsRefused()
    {
        var p = Write("k", [0xEF, 0xBB, 0xBF, .. System.Text.Encoding.ASCII.GetBytes(RunTokenKeyFile.Generate())]);
        Assert.Throws<OwnerFileException>(() => RunTokenKeyFile.Read(p));
    }
}
