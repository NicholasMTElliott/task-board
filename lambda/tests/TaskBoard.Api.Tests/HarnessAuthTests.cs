namespace TaskBoard.Api.Tests;

/// <summary>P3-2 (D19): subscription sign-in is for one person. Startup refuses a board that lets more than one person in.</summary>
public class HarnessAuthTests
{
    private static string Message(ApiFactory f)
    {
        var e = Assert.ThrowsAny<Exception>(() => f.CreateClient());
        for (var inner = e; inner is not null; inner = inner.InnerException)
            if (inner.Message.Contains("D19") || inner.Message.Contains("Harness:Auth")) return inner.Message;
        return e.ToString();
    }

    [Fact]
    public void Subscription_TwoPeople_FailsNamingD19AndThePeople()
    {
        using var f = new ApiFactory { Allowed = ["a@example.com", "b@example.com"] };
        var m = Message(f);
        Assert.Contains("D19", m);
        Assert.Contains("a@example.com", m);
        Assert.Contains("b@example.com", m);
        Assert.Contains("Harness:Auth=apiKey", m);
    }

    [Fact]
    public void ExplicitSubscription_TwoPeople_AlsoFails()
    {
        using var f = new ApiFactory
        {
            Allowed = ["a@example.com", "b@example.com"],
            Settings = new() { ["Harness:Auth"] = "Subscription" },
        };
        Assert.Contains("D19", Message(f));
    }

    [Fact]
    public void Subscription_OnePerson_Starts()
    {
        using var f = new ApiFactory { Allowed = ["a@example.com"] };
        using var c = f.CreateClient();
    }

    [Fact]
    public void Subscription_SameEmailTwiceDifferentCase_IsOnePerson()
    {
        using var f = new ApiFactory { Allowed = ["a@example.com", " A@Example.com "] };
        using var c = f.CreateClient();
    }

    [Fact]
    public void Subscription_OnePersonPlusDevUser_Starts()
    {
        using var f = new ApiFactory { HostEnvironment = "Development", DevUser = "dev@local", Allowed = ["a@example.com"] };
        using var c = f.CreateClient();
    }

    [Fact]
    public void ApiKey_TwoPeople_Starts()
    {
        using var f = new ApiFactory
        {
            Allowed = ["a@example.com", "b@example.com"],
            Settings = new() { ["Harness:Auth"] = "apiKey" },
        };
        using var c = f.CreateClient();
    }

    [Fact]
    public void BadValue_FailsNamingTheKey()
    {
        using var f = new ApiFactory { Settings = new() { ["Harness:Auth"] = "oauth" } };
        var m = Message(f);
        Assert.Contains("Harness:Auth", m);
        Assert.Contains("oauth", m);
    }
}
