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
    public void Seed_takes_the_model_token_line_apart_from_the_seeds_keeps_it_for_the_scan_and_ack_deletes_it()
    {
        using var d = new TempDir();
        var model = "aiboard1." + new string('p', 80) + "." + new string('m', 43);
        var (code, stdout, _) = Run(d.Path, "http://seed.example.com/a\nMODELTOKEN " + model + "\n", "seed", "c1");
        Assert.Equal(0, code);
        var store = new ToolStore(d.Path);
        Assert.Equal(["http://seed.example.com/a"], store.ReadSeeds("c1"));
        Assert.Equal(ToolToken.SeedsHash(["http://seed.example.com/a"]), stdout.Trim()); // the sha covers the seeds only
        Assert.Equal(model, store.ReadModelToken("c1"));

        // a scan built with it finds the token whole, by segment, and by a 48-character piece without the prefix
        var scan = new SecretScan(["aiboard1.tool", model]);
        Assert.True(scan.Contains("q " + new string('p', 48)));
        Assert.True(scan.Contains(new string('m', 43)));
        Assert.False(scan.Contains("pppppppppppppppppppp")); // 20 characters: accepted (D25)

        // it is never exported
        var (_, exported, _) = Run(d.Path, "", "export", "c1");
        Assert.DoesNotContain(new string('p', 20), exported);
        Assert.Equal(0, Run(d.Path, "", "export", "--ack", "c1").Code);
        Assert.Null(store.ReadModelToken("c1"));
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
        // P3-4 (A17): the seed list the run was held to travels with the export, before END.
        Assert.Equal($"LOG {B64(log)}\nTEXT {sha} {B64(text)}\nSEEDS {B64("http://seed.example.com/")}\nEND\n", stdout);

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
        Assert.Contains("\nTRUNC\n", stdout); // the cut is said out loud, not silent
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

    [Fact]
    public void List_prints_only_unacknowledged_logs_that_stopped_being_written_to()
    {
        using var d = new TempDir();
        var store = new ToolStore(d.Path);
        store.AppendLog("old-1", "x");
        store.AppendLog("fresh-1", "x");
        store.AppendLog("acked-1", "x");
        store.Ack("acked-1");
        File.SetLastWriteTimeUtc(Path.Combine(d.Path, "old-1.jsonl"), DateTime.UtcNow.AddMinutes(-30));

        Assert.Equal("old-1\n", Run(d.Path, "", "list", "10").Out);
        Assert.Equal("", Run(d.Path, "", "list", "120").Out);
        Assert.Equal(["fresh-1", "old-1"], Run(d.Path, "", "list", "0").Out.Split('\n', StringSplitOptions.RemoveEmptyEntries).Order());
    }

    [Fact]
    public void Ack_leaves_a_tombstone_that_Prune_removes_after_the_token_lifetime_not_before()
    {
        using var d = new TempDir();
        var store = new ToolStore(d.Path);
        store.AppendLog("c1", "x");
        store.Ack("c1");
        Assert.True(store.IsClosed("c1"));

        store.Prune(TimeSpan.FromHours(48), DateTimeOffset.UtcNow);
        Assert.True(store.IsClosed("c1"));

        File.SetLastWriteTimeUtc(Path.Combine(d.Path, "c1.closed"), DateTime.UtcNow.AddHours(-7));
        store.Prune(TimeSpan.FromHours(48), DateTimeOffset.UtcNow);
        Assert.False(store.IsClosed("c1"));
    }

    [Fact]
    public async Task Prune_keeps_the_state_of_a_run_with_a_call_in_flight_and_drops_only_a_state_whose_files_it_pruned()
    {
        using var d = new TempDir();
        var store = new ToolStore(d.Path);
        var held = store.Run("run-held");
        var idle = store.Run("run-idle");
        var untouched = store.Run("run-untouched");
        held.Save(); idle.Save(); untouched.Save();
        foreach (var run in new[] { "run-held", "run-idle" })
            File.SetLastWriteTimeUtc(Path.Combine(d.Path, "runs", run + ".state"), DateTime.UtcNow.AddDays(-3));

        await held.Gate.WaitAsync(); // a call is in flight
        store.Prune(TimeSpan.FromHours(48), DateTimeOffset.UtcNow);
        held.Gate.Release();

        Assert.Same(held, store.Run("run-held"));           // its files went, its in-memory state stayed
        Assert.NotSame(idle, store.Run("run-idle"));        // pruned and free: evicted, reloaded fresh
        Assert.Same(untouched, store.Run("run-untouched")); // never pruned: never evicted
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
