using System.Security.Cryptography;
using System.Text;
using TaskBoard.Worker.Clients;

namespace TaskBoard.Worker.Tests.Clients;

public class ProjectKeyTests
{
    [Fact]
    public void FromOptions_ProducesKeyWithProjectId()
    {
        var key = ProjectKey.FromOptions(new DbBoardOptions { Project = "widgets" });

        Assert.Equal("widgets", key.Id);
        Assert.Equal("widgets", key.ToString());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("My Project")]
    [InlineData("-x")]
    [InlineData("proof\n")]
    public void FromOptions_FailsFast_NamingTheConfigKey(string? project)
    {
        var options = project is null ? null : new DbBoardOptions { Project = project };
        var ex = Assert.Throws<InvalidOperationException>(() => ProjectKey.FromOptions(options));
        Assert.Contains("DbBoard:Project", ex.Message);
    }

    [Fact]
    public void Constructor_RejectsInvalidSlug()
    {
        Assert.Throws<ArgumentException>(() => new ProjectKey("Has Space"));
    }

    [Fact]
    public void ShortHash_IsFirstFourBytesOfSha256OfTheBareId()
    {
        var expected = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("whitehole")))[..8].ToLowerInvariant();

        var hash = new ProjectKey("whitehole").ShortHash;

        Assert.Equal(expected, hash);
        Assert.Equal(8, hash.Length);
        Assert.Matches("^[0-9a-f]{8}$", hash);
    }

    [Fact]
    public void LegacyHash_IsSha256OfTheOldDbPrefixedIdentifier()
    {
        var expected = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("db:whitehole")))[..8].ToLowerInvariant();

        Assert.Equal(expected, new ProjectKey("whitehole").LegacyHash);
    }

    [Fact]
    public void ShortHash_IsStable_AndDiffersAcrossProjects()
    {
        Assert.Equal(new ProjectKey("project-a").ShortHash, new ProjectKey("project-a").ShortHash);
        // Two projects must not share a container tag ("demo" vs "e2e-demo").
        Assert.NotEqual(new ProjectKey("demo").ShortHash, new ProjectKey("e2e-demo").ShortHash);
    }
}
