using TaskBoard.Worker.Clients;

namespace TaskBoard.Worker.Tests.Clients;

public class TenantIdentifierTests
{
    // ── DB board ────────────────────────────────────────────────────────────

    [Fact]
    public void Create_Db_ProducesProviderPrefixedValue()
    {
        var tenant = TenantIdentifierFactory.Create(new DbBoardOptions { Project = "widgets" });

        Assert.Equal("db", tenant.Provider);
        Assert.Equal("db:widgets", tenant.Value);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void Create_Db_FailsFastWhenProjectMissing(string project)
    {
        var ex = Assert.Throws<InvalidOperationException>(() =>
            TenantIdentifierFactory.Create(new DbBoardOptions { Project = project }));

        // Error message must name the offending config key so operators can fix it.
        Assert.Contains("DbBoard:Project", ex.Message);
    }

    [Fact]
    public void Create_Db_FailsWhenOptionsNull()
    {
        var ex = Assert.Throws<InvalidOperationException>(() => TenantIdentifierFactory.Create(null));
        Assert.Contains("DbBoard:Project", ex.Message);
    }

    // ── ShortHash ───────────────────────────────────────────────────────────

    [Fact]
    public void ShortHash_IsStableForSameValue()
    {
        var t1 = TenantIdentifierFactory.Create(new DbBoardOptions { Project = "project-a" });
        var t2 = TenantIdentifierFactory.Create(new DbBoardOptions { Project = "project-a" });

        Assert.Equal(t1.ShortHash, t2.ShortHash);
    }

    [Fact]
    public void ShortHash_DiffersAcrossDistinctTenants()
    {
        // Critical for Docker container naming: two tenants sharing a card_id must
        // produce different container names so concurrent runs don't collide.
        var a = TenantIdentifierFactory.Create(new DbBoardOptions { Project = "alpha" });
        var b = TenantIdentifierFactory.Create(new DbBoardOptions { Project = "beta" });

        Assert.NotEqual(a.ShortHash, b.ShortHash);
    }

    [Fact]
    public void ShortHash_IsLowerHexAndFitsContainerNames()
    {
        // Docker container names allow [a-zA-Z0-9_.-]; the hash must be safe to embed.
        var tenant = TenantIdentifierFactory.Create(new DbBoardOptions { Project = "widgets" });

        Assert.Equal(8, tenant.ShortHash.Length);
        Assert.Matches("^[0-9a-f]{8}$", tenant.ShortHash);
    }
}
