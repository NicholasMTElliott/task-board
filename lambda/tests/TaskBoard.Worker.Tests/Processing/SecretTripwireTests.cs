using Microsoft.Extensions.Logging.Abstractions;
using TaskBoard.Worker.Clients;
using TaskBoard.Worker.Processing;
using static TaskBoard.Worker.Tests.Helpers.TestGitHelper;

namespace TaskBoard.Worker.Tests.Processing;

/// <summary>
/// The post-agent scan and the commit guard. Every test registers its own unique fake token
/// (registration is process-wide and add-only, so tokens never collide across tests).
/// </summary>
public class SecretTripwireTests : IDisposable
{
    private readonly string _repo = Path.Combine(Path.GetTempPath(), "tripwire-" + Guid.NewGuid().ToString("N")[..12]);
    private readonly string _token = "sk-test-" + Guid.NewGuid().ToString("N");

    public SecretTripwireTests()
    {
        Directory.CreateDirectory(_repo);
        RunGitSync(_repo, "init");
        RunGitSync(_repo, "config", "user.email", "test@test.com");
        RunGitSync(_repo, "config", "user.name", "Test");
        File.WriteAllText(Path.Combine(_repo, ".gitignore"), ".aiboard/\nignored.log\n");
        File.WriteAllText(Path.Combine(_repo, "tracked.txt"), "tracked\n");
        RunGitSync(_repo, "add", ".");
        RunGitSync(_repo, "commit", "-m", "initial");
        SecretRedactor.Register(_token);
    }

    public void Dispose()
    {
        try
        {
            foreach (var f in Directory.EnumerateFiles(_repo, "*", SearchOption.AllDirectories))
                File.SetAttributes(f, FileAttributes.Normal);
            Directory.Delete(_repo, recursive: true);
        }
        catch { }
    }

    private Task Scan() => SecretTripwire.AfterAgentAsync(_repo, NullLogger.Instance, CancellationToken.None);

    private void Put(string relative, string content)
    {
        var path = Path.Combine(_repo, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    [Fact]
    public async Task AiboardFile_WithToken_ThrowsWithRelativePath()
    {
        Put(".aiboard/updates/new-x.md", $"here: {_token}\n");

        var ex = await Assert.ThrowsAsync<SecretLeakException>(Scan);

        Assert.Contains(".aiboard/updates/new-x.md", ex.Message);
        Assert.DoesNotContain(_token, ex.Message);
        Assert.DoesNotContain(_repo, ex.Message); // relative path only
    }

    [Fact]
    public async Task UntrackedSourceFile_WithToken_Throws()
    {
        Put("src/Leak.cs", $"const string K = \"{_token}\";\n");

        var ex = await Assert.ThrowsAsync<SecretLeakException>(Scan);

        Assert.Contains("src/Leak.cs", ex.Message);
        Assert.DoesNotContain(_token, ex.Message);
    }

    [Fact]
    public async Task NestedUntrackedDirectory_WithToken_Throws()
    {
        Put("a/b/c/deep/leak.txt", _token);

        var ex = await Assert.ThrowsAsync<SecretLeakException>(Scan);

        Assert.Contains("a/b/c/deep/leak.txt", ex.Message);
    }

    [Fact]
    public async Task TrackedModifiedFile_WithToken_Throws()
    {
        File.AppendAllText(Path.Combine(_repo, "tracked.txt"), $"added {_token}\n");

        var ex = await Assert.ThrowsAsync<SecretLeakException>(Scan);

        Assert.Contains("tracked.txt", ex.Message);
    }

    [Fact]
    public async Task IgnoredFile_WithToken_IsNotAHit()
    {
        Put("ignored.log", _token);

        await Scan(); // no throw: git would never commit it
    }

    [Fact]
    public async Task CleanWorktree_NoHit()
    {
        Put("src/Clean.cs", "class Clean {}\n");
        Put(".aiboard/notes.md", "nothing here\n");

        await Scan();
    }

    [Fact]
    public async Task FileNameHoldingTheToken_Throws_WithoutEchoingIt()
    {
        Put($"{_token}.txt", "x");

        var ex = await Assert.ThrowsAsync<SecretLeakException>(Scan);

        Assert.DoesNotContain(_token, ex.Message);
    }

    [Fact]
    public async Task Symlink_ToAFileWithTheToken_IsNotFollowed()
    {
        var outside = Path.Combine(Path.GetTempPath(), "tripwire-outside-" + Guid.NewGuid().ToString("N")[..8] + ".txt");
        File.WriteAllText(outside, _token);
        try
        {
            try
            {
                File.CreateSymbolicLink(Path.Combine(_repo, "link.txt"), outside);
                Directory.CreateDirectory(Path.Combine(_repo, ".aiboard"));
                File.CreateSymbolicLink(Path.Combine(_repo, ".aiboard", "link.md"), outside);
            }
            catch (Exception e) when (e is UnauthorizedAccessException or IOException or PlatformNotSupportedException)
            {
                return; // this machine cannot create symlinks without elevation: nothing to prove here
            }

            await Scan(); // the links are skipped; the target is outside the worktree
        }
        finally
        {
            File.Delete(outside);
        }
    }

    [Fact]
    public async Task UnregisteredText_IsNotAHit()
    {
        Put("src/Other.txt", "sk-test-" + Guid.NewGuid().ToString("N"));

        await Scan();
    }

    [Fact]
    public void FileContains_TokenStraddlingTheChunkBoundary_IsFound()
    {
        var path = Path.Combine(_repo, "big.bin");
        var needle = ProcessRunner.Utf8NoBom.GetBytes(_token);
        using (var fs = File.Create(path))
        {
            var pad = new byte[64 * 1024 - 7]; // the token starts 7 bytes before the first chunk ends
            Array.Fill(pad, (byte)'x');
            fs.Write(pad);
            fs.Write(needle);
            fs.Write(new byte[200_000]);
        }

        Assert.True(SecretTripwire.FileContains(path, [needle]));
    }

    [Fact]
    public void FileContains_NoToken_False()
    {
        var path = Path.Combine(_repo, "none.bin");
        File.WriteAllBytes(path, new byte[300_000]);
        Assert.False(SecretTripwire.FileContains(path, [ProcessRunner.Utf8NoBom.GetBytes(_token)]));
    }

    // ── commit guard ────────────────────────────────────────────────────────

    [Fact]
    public async Task GuardCommit_StagedFileWithToken_Throws_AndUnstagesNothing()
    {
        Put("src/Leak.cs", _token);
        RunGitSync(_repo, "add", ".");

        var ex = await Assert.ThrowsAsync<SecretLeakException>(
            () => SecretTripwire.GuardCommitAsync(_repo, "msg", CancellationToken.None));

        Assert.Contains("src/Leak.cs", ex.Message);
        Assert.Contains("src/Leak.cs", RunGitSyncWithOutput(_repo, "diff", "--cached", "--name-only"));
    }

    [Fact]
    public async Task GuardCommit_TokenInMessage_Throws()
    {
        await Assert.ThrowsAsync<SecretLeakException>(
            () => SecretTripwire.GuardCommitAsync(_repo, $"fix {_token}", CancellationToken.None));
    }

    [Fact]
    public async Task GuardCommit_CleanStage_Passes()
    {
        Put("src/Clean.cs", "class Clean {}\n");
        RunGitSync(_repo, "add", ".");

        await SecretTripwire.GuardCommitAsync(_repo, "msg", CancellationToken.None);
    }

    [Fact]
    public async Task GitWorkspaceManagerCommit_WithTokenInTrackedFile_DoesNotCommit()
    {
        var before = RunGitSyncWithOutput(_repo, "rev-parse", "HEAD");
        Put("src/Leak.cs", $"// {_token}\n");
        var git = new GitWorkspaceManager(NullLogger<GitWorkspaceManager>.Instance);

        await Assert.ThrowsAsync<SecretLeakException>(
            () => git.CommitAsync(_repo, "Agent: work", CancellationToken.None));

        Assert.Equal(before, RunGitSyncWithOutput(_repo, "rev-parse", "HEAD"));
    }

    [Fact]
    public async Task GitWorkspaceManagerCommit_Clean_StillCommits()
    {
        var before = RunGitSyncWithOutput(_repo, "rev-parse", "HEAD");
        Put("src/Clean.cs", "class Clean {}\n");
        var git = new GitWorkspaceManager(NullLogger<GitWorkspaceManager>.Instance);

        await git.CommitAsync(_repo, "Agent: work", CancellationToken.None);

        Assert.NotEqual(before, RunGitSyncWithOutput(_repo, "rev-parse", "HEAD"));
    }

    [Fact]
    public async Task GitWorkspaceManagerCommitMerge_WithTokenStaged_DoesNotCommit()
    {
        var before = RunGitSyncWithOutput(_repo, "rev-parse", "HEAD");
        Put("merged.txt", _token);
        var git = new GitWorkspaceManager(NullLogger<GitWorkspaceManager>.Instance);

        await Assert.ThrowsAsync<SecretLeakException>(
            () => git.CommitMergeAsync(_repo, "main", "feature", CancellationToken.None));

        Assert.Equal(before, RunGitSyncWithOutput(_repo, "rev-parse", "HEAD"));
    }

    [Fact]
    public async Task GuardCommit_ScansTheStagedBlob_NotTheWorkingCopy()
    {
        Put("src/Leak.cs", _token);
        RunGitSync(_repo, "add", ".");
        Put("src/Leak.cs", "clean now\n"); // the working copy no longer holds it; the index still does

        var ex = await Assert.ThrowsAsync<SecretLeakException>(
            () => SecretTripwire.GuardCommitAsync(_repo, "msg", CancellationToken.None));

        Assert.Contains("src/Leak.cs", ex.Message);
    }

    [Fact]
    public async Task GuardCommit_StagedSymlinkEntry_TargetTextIsScanned()
    {
        // A symlink is a blob holding its target text. Build the index entry directly, so no OS symlink is needed.
        var blobFile = Path.Combine(Path.GetTempPath(), "tripwire-blob-" + Guid.NewGuid().ToString("N")[..8]);
        File.WriteAllText(blobFile, $"../../{_token}");
        try
        {
            var sha = RunGitSyncWithOutput(_repo, "hash-object", "-w", blobFile);
            RunGitSync(_repo, "update-index", "--add", "--cacheinfo", $"120000,{sha},latest.txt");
        }
        finally { File.Delete(blobFile); }

        var ex = await Assert.ThrowsAsync<SecretLeakException>(
            () => SecretTripwire.GuardCommitAsync(_repo, "msg", CancellationToken.None));

        Assert.Contains("latest.txt", ex.Message);
        Assert.DoesNotContain(_token, ex.Message);
    }

    [Fact]
    public async Task GuardCommit_StagedBlobGitCannotSupply_FailsClosed()
    {
        // An index entry whose object does not exist (--info-only lets it in).
        RunGitSync(_repo, "update-index", "--add", "--info-only", "--cacheinfo",
            $"100644,{new string('a', 40)},ghost.txt");

        var ex = await Assert.ThrowsAsync<SecretLeakException>(
            () => SecretTripwire.GuardCommitAsync(_repo, "msg", CancellationToken.None));

        Assert.Contains("ghost.txt", ex.Message);
        Assert.Contains("refusing", ex.Message);
    }

    [Fact]
    public async Task GuardCommit_StagedFileNameWithTheToken_Throws()
    {
        Put($"{_token}.txt", "x");
        RunGitSync(_repo, "add", ".");

        var ex = await Assert.ThrowsAsync<SecretLeakException>(
            () => SecretTripwire.GuardCommitAsync(_repo, "msg", CancellationToken.None));

        Assert.DoesNotContain(_token, ex.Message);
    }

    [Fact]
    public async Task ThrowIfLeakOnFailure_Hit_ThrowsLeakWithTheOriginalAsInner()
    {
        Put("src/Leak.cs", _token);
        var original = new TimeoutException("agent timed out");

        var ex = await Assert.ThrowsAsync<SecretLeakException>(
            () => SecretTripwire.ThrowIfLeakOnFailureAsync(_repo, original, NullLogger.Instance));

        Assert.Same(original, ex.InnerException);
        Assert.Contains("src/Leak.cs", ex.Message);
    }

    [Fact]
    public async Task ThrowIfLeakOnFailure_Clean_DoesNotThrow()
    {
        Put("src/Clean.cs", "x");
        await SecretTripwire.ThrowIfLeakOnFailureAsync(_repo, new TimeoutException("t"), NullLogger.Instance);
    }

    [Fact]
    public async Task GuardAgentCall_FailingCallThatLeaked_LeakReplacesTheFailure()
    {
        var ex = await Assert.ThrowsAsync<SecretLeakException>(() => SecretTripwire.GuardAgentCallAsync<int>(
            _repo, NullLogger.Instance,
            () =>
            {
                Put(".aiboard/updates/notes.md", _token); // a timed-out candidate's scratch file
                throw new TimeoutException("timed out");
            }, CancellationToken.None));

        Assert.IsType<TimeoutException>(ex.InnerException);
    }

    [Fact]
    public async Task GuardAgentCall_FailingCallThatDidNotLeak_KeepsTheOriginalFailure()
    {
        await Assert.ThrowsAsync<TimeoutException>(() => SecretTripwire.GuardAgentCallAsync<int>(
            _repo, NullLogger.Instance, () => throw new TimeoutException("timed out"), CancellationToken.None));
    }

    [Fact]
    public void ThrowIfDecodedLeak_DecodedUtf16Text_Throws()
    {
        // A UTF-16 file with a BOM: a UTF-8 byte scan misses it, decoding restores the literal token.
        var path = Path.Combine(_repo, ".aiboard", "u16.md");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, $"note {_token}", System.Text.Encoding.Unicode);
        Assert.False(SecretTripwire.FileContains(path, [ProcessRunner.Utf8NoBom.GetBytes(_token)]));

        var decoded = File.ReadAllText(path);

        Assert.Throws<SecretLeakException>(() => SecretTripwire.ThrowIfDecodedLeak(decoded, ".aiboard/u16.md"));
    }

    [Fact]
    public void StepFilesReadAgentFile_Utf16FileWithToken_Throws()
    {
        var path = Path.Combine(_repo, ".aiboard", "step-result.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, $"{{\"verdict\":\"{_token}\"}}", System.Text.Encoding.Unicode);

        Assert.Throws<SecretLeakException>(
            () => TaskBoard.Worker.Processing.Steps.StepFiles.ReadAgentFile(_repo, ".aiboard/step-result.json"));
    }

    [Fact]
    public async Task ModeManifest_LineWithTheToken_IsRefusedBeforeLogging()
    {
        Put(".aiboard/git-mode-changes.txt", $"+x scripts/{_token}.sh\n");
        File.WriteAllText(Path.Combine(_repo, "tracked.txt"), "tracked\nmore\n");
        var git = new GitWorkspaceManager(NullLogger<GitWorkspaceManager>.Instance);

        var ex = await Assert.ThrowsAsync<SecretLeakException>(() => git.CommitAsync(_repo, "msg", CancellationToken.None));

        Assert.DoesNotContain(_token, ex.Message);
    }

    [Fact]
    public void ScrubAiboard_LinkNameWithTheToken_IsNotReturnedOrLoggedVerbatim()
    {
        var target = Path.Combine(_repo, "target.txt");
        File.WriteAllText(target, "x");
        Directory.CreateDirectory(Path.Combine(_repo, ".aiboard"));
        try
        {
            File.CreateSymbolicLink(Path.Combine(_repo, ".aiboard", $"{_token}.md"), target);
        }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException or PlatformNotSupportedException)
        {
            return; // cannot create symlinks without elevation here
        }

        var removed = WorktreeLinks.ScrubAiboard(_repo);

        Assert.DoesNotContain(removed, r => r.Contains(_token));
    }

    // ── guarded merge ──────────────────────────────────────────────────────

    private string PrepareDivergedBranches()
    {
        RunGitSync(_repo, "branch", "-M", "main");
        RunGitSync(_repo, "checkout", "-b", "feature");
        Put("feature.txt", "feature work\n");
        RunGitSync(_repo, "add", ".");
        RunGitSync(_repo, "commit", "-m", "feature");
        RunGitSync(_repo, "checkout", "main");
        Put("main.txt", "main work\n");
        RunGitSync(_repo, "add", ".");
        RunGitSync(_repo, "commit", "-m", "main");
        return "feature";
    }

    [Fact]
    public async Task MergeNoFf_CleanMerge_CreatesAMergeCommitThroughTheGuardedPath()
    {
        var feature = PrepareDivergedBranches();
        var git = new GitWorkspaceManager(NullLogger<GitWorkspaceManager>.Instance);

        var status = await git.MergeNoFfAsync(_repo, feature, "Merge #1: Add a feature", CancellationToken.None);

        Assert.Equal(MergeStatus.Merged, status);
        Assert.Equal("1", RunGitSyncWithOutput(_repo, "rev-list", "--merges", "--count", "HEAD"));
        Assert.Equal("Merge #1: Add a feature", RunGitSyncWithOutput(_repo, "log", "-1", "--format=%s"));
    }

    [Fact]
    public async Task MergeNoFf_AlreadyUpToDate_IsDetectedByMergeHead_NotByGitsEnglishOutput()
    {
        RunGitSync(_repo, "branch", "-M", "main");
        RunGitSync(_repo, "branch", "feature"); // same commit as main: nothing to merge
        var head = RunGitSyncWithOutput(_repo, "rev-parse", "HEAD");
        var git = new GitWorkspaceManager(NullLogger<GitWorkspaceManager>.Instance);

        var status = await git.MergeNoFfAsync(_repo, "feature", "Merge #1: nothing", CancellationToken.None);

        Assert.Equal(MergeStatus.AlreadyUpToDate, status);
        Assert.Equal(head, RunGitSyncWithOutput(_repo, "rev-parse", "HEAD"));
        Assert.False(File.Exists(Path.Combine(_repo, ".git", "MERGE_HEAD")));
    }

    [Fact]
    public async Task PreGitWriteScan_StagedOnlyToken_CleanWorkingCopy_Throws()
    {
        Put("src/Leak.cs", _token);
        RunGitSync(_repo, "add", ".");
        Put("src/Leak.cs", "clean now\n");

        await Assert.ThrowsAsync<SecretLeakException>(
            () => SecretTripwire.PreGitWriteScanAsync(_repo, NullLogger.Instance, CancellationToken.None));
    }

    [Fact]
    public async Task PreGitWriteScan_NotAGitDirectory_FailsClosed()
    {
        var plain = Path.Combine(Path.GetTempPath(), "tripwire-plain-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(plain);
        try
        {
            await Assert.ThrowsAsync<SecretLeakException>(
                () => SecretTripwire.PreGitWriteScanAsync(plain, NullLogger.Instance, CancellationToken.None));
        }
        finally { Directory.Delete(plain, recursive: true); }
    }

    [Fact]
    public void ThrowIfJsonDecodedLeak_EscapedValue_Throws()
    {
        var escaped = "\\u0073" + _token[1..];
        Assert.Throws<SecretLeakException>(
            () => SecretTripwire.ThrowIfJsonDecodedLeak($"{{\"verdict\":\"{escaped}\"}}", ".aiboard/step-result.json"));
        // Not JSON, or clean JSON: no throw.
        SecretTripwire.ThrowIfJsonDecodedLeak("not json", "x");
        SecretTripwire.ThrowIfJsonDecodedLeak("{\"a\":\"b\"}", "x");
    }

    [Fact]
    public void LeakException_ToString_NeverPrintsTheInnerExceptionChain()
    {
        var inner = new InvalidOperationException("provider said " + _token);
        var ex = new SecretLeakException("The agent wrote the Claude token into a.txt.", inner);

        var text = ex.ToString();

        Assert.DoesNotContain(_token, text);
        Assert.Contains("InvalidOperationException", text);
        Assert.Same(inner, ex.InnerException); // still available in-process
    }

    [Fact]
    public async Task MergeNoFf_TokenInTheMessage_ThrowsBeforeGitRuns()
    {
        var feature = PrepareDivergedBranches();
        var head = RunGitSyncWithOutput(_repo, "rev-parse", "HEAD");
        var git = new GitWorkspaceManager(NullLogger<GitWorkspaceManager>.Instance);

        await Assert.ThrowsAsync<SecretLeakException>(
            () => git.MergeNoFfAsync(_repo, feature, $"Merge #1: {_token}", CancellationToken.None));

        Assert.Equal(head, RunGitSyncWithOutput(_repo, "rev-parse", "HEAD"));
        Assert.False(File.Exists(Path.Combine(_repo, ".git", "MERGE_HEAD")), "git merge never ran");
    }

    [Fact]
    public async Task MergeNoFf_TokenInMergedContent_NoCommit()
    {
        RunGitSync(_repo, "branch", "-M", "main");
        RunGitSync(_repo, "checkout", "-b", "feature");
        Put("leaky.txt", _token);
        RunGitSync(_repo, "add", ".");
        RunGitSync(_repo, "commit", "-m", "feature with token");
        RunGitSync(_repo, "checkout", "main");
        Put("main.txt", "main work\n");
        RunGitSync(_repo, "add", ".");
        RunGitSync(_repo, "commit", "-m", "main");
        var head = RunGitSyncWithOutput(_repo, "rev-parse", "HEAD");
        var git = new GitWorkspaceManager(NullLogger<GitWorkspaceManager>.Instance);

        await Assert.ThrowsAsync<SecretLeakException>(
            () => git.MergeNoFfAsync(_repo, "feature", "Merge #1: ok", CancellationToken.None));

        Assert.Equal(head, RunGitSyncWithOutput(_repo, "rev-parse", "HEAD"));
    }
}
