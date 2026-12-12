namespace TaskBoard.RunTokens.Tests;

public class UrlCanonicalTests
{
    [Theory]
    [InlineData("HTTP://EX.com:80/", "http://ex.com/")]
    [InlineData("HTTPS://EX.com:443/x", "https://ex.com/x")]
    [InlineData("https://Ex.COM:443/Path?Q=1", "https://ex.com/Path?Q=1")]
    [InlineData("https://ex.com", "https://ex.com/")]
    [InlineData("http://a.example.com/x#frag", "http://a.example.com/x")]
    [InlineData("http://a.example.com/x?y=1#frag", "http://a.example.com/x?y=1")]
    public void Normal_form(string input, string expected) => Assert.Equal(expected, UrlCanonical.Canonical(input));

    [Fact]
    public void A_fragment_only_difference_is_the_same_URL() =>
        Assert.Equal(UrlCanonical.Canonical("http://ex.com/a#one"), UrlCanonical.Canonical("http://ex.com/a#two"));

    [Fact]
    public void Idn_and_punycode_hosts_agree() =>
        Assert.Equal(UrlCanonical.Canonical("http://bücher.example/"), UrlCanonical.Canonical("http://xn--bcher-kva.example/"));

    [Theory]
    [InlineData("http://ex.com/%41", "http://ex.com/A")]
    [InlineData("http://ex.com/a/%2e%2e/b", "http://ex.com/b")]
    [InlineData("http://ex.com/a/./b", "http://ex.com/a/b")]
    public void Escapes_and_dot_segments_settle_to_one_form(string input, string expected) =>
        Assert.Equal(expected, UrlCanonical.Canonical(input));

    [Theory]
    [InlineData("http://user@ex.com/")]
    [InlineData("http://user:pass@ex.com/")]
    [InlineData("http://ex.com:443/")]
    [InlineData("https://ex.com:80/")]
    [InlineData("HTTP://EX.com:443/")]
    [InlineData("http://ex.com:8080/")]
    [InlineData("https://ex.com:8443/")]
    [InlineData("http://127.0.0.1/")]
    [InlineData("http://[::1]/")]
    [InlineData("http://2130706433/")]
    [InlineData("http://ex.com./")]
    [InlineData("ftp://ex.com/")]
    [InlineData("javascript:alert(1)")]
    [InlineData("http://ex.com\\evil/")]
    [InlineData("http://ex.com/a b")]
    [InlineData("http://ex.com/\u0001")]
    [InlineData("/relative")]
    [InlineData("")]
    [InlineData(null)]
    public void Rejected(string? input) => Assert.Null(UrlCanonical.Canonical(input));

    [Fact]
    public void Too_long_is_rejected()
    {
        Assert.Null(UrlCanonical.Canonical("http://ex.com/" + new string('a', UrlCanonical.MaxLength)));
        Assert.NotNull(UrlCanonical.Canonical("http://ex.com/" + new string('a', UrlCanonical.MaxLength - 20)));
    }

    [Theory]
    [InlineData("HTTPS://EX.com:443/a/%2e%2e/%41#x")]
    [InlineData("https://bücher.example/ä?q=ö")]
    public void Canonical_is_idempotent(string input)
    {
        var once = UrlCanonical.Canonical(input)!;
        Assert.Equal(once, UrlCanonical.Canonical(once));
        Assert.True(UrlCanonical.IsCanonical(once));
        Assert.False(UrlCanonical.IsCanonical(input));
    }
}
