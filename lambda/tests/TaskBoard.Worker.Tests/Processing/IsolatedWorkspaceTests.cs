using Microsoft.Extensions.Logging.Abstractions;
using TaskBoard.Worker.Clients;
using TaskBoard.Worker.Processing;

namespace TaskBoard.Worker.Tests.Processing;

/// <summary>P3-3 (B2): an isolated workspace is a plain folder. Making it, scanning it and removing it never call git.</summary>
public class IsolatedWorkspaceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "aiboard-isolated-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly string _repo;

    public IsolatedWorkspaceTests()
    {
        _repo = Path.Combine(_root, "repo");
        Directory.CreateDirectory(_repo);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
    }

    private static GitWorkspaceManager Manager() => new(NullLogger<GitWorkspaceManager>.Instance);

    /// <summary>Runs <paramref name="body"/> with no <c>git</c> reachable at all: any git call would throw.</summary>
    private static async Task WithoutGit(Func<Task> body)
    {
        var saved = Environment.GetEnvironmentVariable("PATH");
        var empty = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "aiboard-nogit-" + Guid.NewGuid().ToString("N")[..8])).FullName;
        try
        {
            Environment.SetEnvironmentVariable("PATH", empty);
            await body();
        }
        finally
        {
            Environment.SetEnvironmentVariable("PATH", saved);
            Directory.Delete(empty, recursive: true);
        }
    }

    [Fact]
    public async Task Create_MakesAnEmptyFolderUnderTheIsolatedDirectory_WithNoGit_AndEveryTimeANewOne()
    {
        string a = "", b = "";
        await WithoutGit(() =>
        {
            a = Manager().CreateIsolatedWorkspace(_repo, "42");
            b = Manager().CreateIsolatedWorkspace(_repo, "42");
            return Task.CompletedTask;
        });

        Assert.NotEqual(a, b);
        Assert.True(GitWorkspaceManager.IsUntrustedWorktree(a));
        Assert.Equal(Path.GetFullPath(Path.Combine(_repo + "-worktrees", GitWorkspaceManager.IsolatedRunDir)), Path.GetDirectoryName(a));
        Assert.Empty(Directory.GetFileSystemEntries(a));
        Assert.False(Directory.Exists(Path.Combine(a, ".git")) || File.Exists(Path.Combine(a, ".git")));
    }

    [Fact]
    public void Remove_DeletesTheFolderWithItsContent_AndIsIdempotent()
    {
        var path = Manager().CreateIsolatedWorkspace(_repo, "42");
        Directory.CreateDirectory(Path.Combine(path, ".aiboard", "deep"));
        File.WriteAllText(Path.Combine(path, ".aiboard", "deep", "f.txt"), "x");
        File.WriteAllText(Path.Combine(path, "CLAUDE.md"), "planted");

        Assert.True(Manager().RemoveIsolatedWorkspace(path));
        Assert.False(Directory.Exists(path));
        Assert.True(Manager().RemoveIsolatedWorkspace(path));
    }

    [Fact]
    public void Remove_DoesNotFollowALinkOutOfTheFolder()
    {
        var outside = Path.Combine(_root, "outside");
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(outside, "keep.txt"), "keep");
        var path = Manager().CreateIsolatedWorkspace(_repo, "42");
        try { Directory.CreateSymbolicLink(Path.Combine(path, "link"), outside); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return; } // no symlink right: nothing to prove here

        Assert.True(Manager().RemoveIsolatedWorkspace(path));
        Assert.True(File.Exists(Path.Combine(outside, "keep.txt")));
    }

    [Fact]
    public async Task Sweep_RemovesOnlyOldIsolatedFolders_WithNoGit()
    {
        var oldOne = Manager().CreateIsolatedWorkspace(_repo, "1");
        var fresh = Manager().CreateIsolatedWorkspace(_repo, "2");
        Directory.SetLastWriteTimeUtc(oldOne, DateTime.UtcNow.AddDays(-3));
        var removed = 0;
        await WithoutGit(async () => removed = await Manager().SweepStaleUntrustedWorktreesAsync(_repo, TimeSpan.FromHours(24), CancellationToken.None));

        Assert.Equal(1, removed);
        Assert.False(Directory.Exists(oldOne));
        Assert.True(Directory.Exists(fresh));
    }

    // ── the tripwire, with nothing to ask git ──

    [Fact]
    public async Task Tripwire_ScansEveryFileOfAnIsolatedWorkspace_WithoutGit()
    {
        const string registered = "isolated-workspace-credential-0123456789";
        SecretRedactor.Register(registered);
        var path = Manager().CreateIsolatedWorkspace(_repo, "42");
        Directory.CreateDirectory(Path.Combine(path, "notes"));
        File.WriteAllText(Path.Combine(path, "notes", "plain.txt"), "nothing here");

        await WithoutGit(async () =>
        {
            await SecretTripwire.AfterAgentAsync(path, null, CancellationToken.None); // clean: passes
            File.WriteAllText(Path.Combine(path, "notes", "found.txt"), "leading text " + registered);
            // a file git would never list (outside .aiboard, untracked in a non-repo) is still read
            await Assert.ThrowsAsync<SecretLeakException>(() => SecretTripwire.AfterAgentAsync(path, null, CancellationToken.None));
        });
    }

    [Fact]
    public async Task Tripwire_ChecksFileNamesOfAnIsolatedWorkspace_Too()
    {
        const string registered = "isolated-file-name-credential-0123456789";
        SecretRedactor.Register(registered);
        var path = Manager().CreateIsolatedWorkspace(_repo, "42");
        File.WriteAllText(Path.Combine(path, registered + ".txt"), "x");
        await Assert.ThrowsAsync<SecretLeakException>(() => SecretTripwire.AfterAgentAsync(path, null, CancellationToken.None));
    }

    [Fact]
    public async Task Tripwire_DoesNotFollowALink()
    {
        const string registered = "isolated-link-credential-0123456789";
        SecretRedactor.Register(registered);
        var outside = Path.Combine(_root, "outside2");
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(outside, "secret.txt"), registered);
        var path = Manager().CreateIsolatedWorkspace(_repo, "42");
        try { Directory.CreateSymbolicLink(Path.Combine(path, "link"), outside); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return; }

        await SecretTripwire.AfterAgentAsync(path, null, CancellationToken.None); // the link is not read: no hit
    }
}
