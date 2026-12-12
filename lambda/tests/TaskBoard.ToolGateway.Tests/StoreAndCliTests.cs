using System.Security.Cryptography;
using System.Text;
using TaskBoard.RunTokens;

namespace TaskBoard.ToolGateway.Tests;

public sealed class TempDir : IDisposable
{
    public string Path { get; } = Directory.CreateTempSubdirectory("aiboard-toolstore-").FullName;
    public void Dispose() { try { Directory.Delete(Path, true); } catch (IOException) { } }
}

public class StoreAndCliTests
{
    private static (int Code, string Out, string Err) Run(string logDir, string input, params string[] args)
    {
        using var output = new MemoryStream();
        using var error = new StringWriter();
        var code = Cli.Run(args, new StringReader(input), output, error, logDir);
        return (code, Encoding.UTF8.GetString(output.ToArray()), error.ToString());
    }

    [Fact]
    public void Seed_canonicalises_dedupes_caps_and_prints_the_sha_the_worker_signs()
    {
        using var d = new TempDir();
        var input = string.Join('\n',
            new[] { "HTTP://Seed.Example.com:80/a#x", "http://seed.example.com/a", "http://127.0.0.1/", "ftp://x.example.com/", "", "  http://other.example.com/b  " }
            .Concat(Enumerable.Range(0, 40).Select(i => $"http://e{i}.example.com/")));
        var (code, stdout, _) = Run(d.Path, input, "seed", "aiboard-run-1");
        Assert.Equal(0, code);

        var store = new ToolStore(d.Path);
        var seeds = store.ReadSeeds("aiboard-run-1");
        Assert.Equal(ToolToken.MaxSeeds, seeds.Count);
        Assert.Equal("http://seed.example.com/a", seeds[0]);
        Assert.Equal("http://other.example.com/b", seeds[1]);
        Assert.Equal(ToolToken.SeedsHash(seeds), stdout.Trim());
        // The worker computes the same sha from the raw lines without a gateway round trip.
        Assert.Equal(stdout.Trim(), ToolToken.SeedsHash(ToolToken.CanonicalSeeds(input.Split('\n').Select(l => l.Trim()))));
    }

    [Fact]
    public void Empty_seed_input_gives_the_hash_of_nothing()
    {
        using var d = new TempDir();
        var (_, stdout, _) = Run(d.Path, "", "seed", "c1");
        Assert.Equal(ToolToken.SeedsHash([]), stdout.Trim());
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData([])), stdout.Trim());
    }

    [Theory]
    [InlineData("../x")] [InlineData("a/b")] [InlineData("a.b")] [InlineData("")] [InlineData("-x")] [InlineData("a b")]
    public void Container_names_that_could_escape_the_folder_are_refused(string name)
    {
        using var d = new TempDir();
        Assert.Equal(2, Run(d.Path, "", "seed", name).Code);
        Assert.Equal(2, Run(d.Path, "", "export", name).Code);
        Assert.Equal(2, Run(d.Path, "", "export", "--ack", name).Code);
    }

    [Fact]
    public void Export_frames_the_log_and_the_texts_and_ack_removes_them()
    {
        using var d = new TempDir();
        var store = new ToolStore(d.Path);
        store.AppendLog("c1", "{\"a\":1}");
        store.AppendLog("c1", "{\"a\":2}");
        var sha = store.SaveText("c1", "page text ä");
        store.WriteSeeds("c1", ["http://seed.example.com/"]);

        var (code, stdout, _) = Run(d.Path, "", "export", "c1");
        Assert.Equal(0, code);
        var log = "{\"a\":1}\n{\"a\":2}\n";
        var text = "page text ä";
        string B64(string s) => Convert.ToBase64String(Encoding.UTF8.GetBytes(s));
        Assert.Equal($"LOG {B64(log)}\nTEXT {sha} {B64(text)}\nEND\n", stdout);

        Assert.Equal(0, Run(d.Path, "", "export", "--ack", "c1").Code);
        var (_, after, _) = Run(d.Path, "", "export", "c1");
        Assert.Equal("LOG \nEND\n", after);
        Assert.Empty(store.ReadSeeds("c1"));
    }

    [Fact]
    public void Export_cuts_an_oversized_log_to_whole_lines_and_skips_oversized_texts()
    {
        using var d = new TempDir();
        var store = new ToolStore(d.Path);
        var line = new string('x', 999);
        for (var i = 0; i < 1200; i++) store.AppendLog("c1", line);
        var big = new string('b', ToolStore.MaxTextExportBytes + 1);
        var sha = store.SaveText("c1", big);

        var (_, stdout, _) = Run(d.Path, "", "export", "c1");
        var header = stdout[..stdout.IndexOf('\n')];
        var logBytes = Convert.FromBase64String(header["LOG ".Length..]);
        Assert.True(logBytes.Length <= ToolStore.MaxLogExportBytes);
        Assert.Equal(0, logBytes.Length % 1000); // whole lines only
        Assert.Contains($"SKIP {sha}\n", stdout);
        Assert.DoesNotContain(big, stdout);
    }

    [Fact]
    public void Prune_removes_old_files_and_keeps_new_ones()
    {
        using var d = new TempDir();
        var store = new ToolStore(d.Path);
        store.AppendLog("old", "x");
        store.AppendLog("new", "x");
        File.SetLastWriteTimeUtc(Path.Combine(d.Path, "old.jsonl"), DateTime.UtcNow.AddDays(-3));
        Assert.Equal(1, store.Prune(TimeSpan.FromHours(48), DateTimeOffset.UtcNow));
        Assert.False(File.Exists(Path.Combine(d.Path, "old.jsonl")));
        Assert.True(File.Exists(Path.Combine(d.Path, "new.jsonl")));
    }

    [Theory]
    [InlineData("..")] [InlineData(".")] [InlineData("a/b")] [InlineData("")]
    public void Run_ids_that_could_escape_the_folder_are_refused(string run)
    {
        using var d = new TempDir();
        Assert.Throws<ArgumentException>(() => new ToolStore(d.Path).Run(run));
    }

    [Fact]
    public void The_secret_scan_finds_a_value_embedded_at_every_base64_alignment()
    {
        var secret = "aiboard1." + Convert.ToBase64String(RandomNumberGenerator.GetBytes(60)).Replace('=', 'A') + ".mac";
        var scan = new SecretScan([secret]);
        foreach (var prefix in new[] { "", "a", "ab", "abc", "abcd" })
            foreach (var suffix in new[] { "", "z", "zz", "zzz" })
            {
                var bytes = Encoding.UTF8.GetBytes(prefix + secret + suffix);
                Assert.True(scan.Contains(Convert.ToBase64String(bytes)), $"std {prefix.Length}/{suffix.Length}");
                Assert.True(scan.Contains(Convert.ToBase64String(bytes).Replace('+', '-').Replace('/', '_')), $"url {prefix.Length}/{suffix.Length}");
                Assert.True(scan.Contains(Uri.EscapeDataString(Convert.ToBase64String(bytes))), $"escaped {prefix.Length}/{suffix.Length}");
                Assert.True(scan.Contains(Convert.ToHexStringLower(bytes)), $"hex {prefix.Length}/{suffix.Length}");
            }
        Assert.False(scan.Contains("https://example.com/a/path?q=ordinary+words"));
        Assert.False(scan.Contains(null));
    }
}
