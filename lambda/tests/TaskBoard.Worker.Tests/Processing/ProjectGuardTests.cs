using TaskBoard.Worker.Clients;
using TaskBoard.Worker.Processing;
using TaskBoard.Worker.Tests.Helpers;

namespace TaskBoard.Worker.Tests.Processing;

public class ProjectGuardTests
{
    [Fact]
    public async Task ExistingProject_ReturnsNull()
    {
        await using var ds = await TestDb.TryOpenAsync();
        if (ds is null) return;
        var id = "guard-" + Guid.NewGuid().ToString("N")[..10];
        await TestDb.EnsureProjectAsync(ds, id);
        try
        {
            Assert.Null(await ProjectGuard.CheckAsync(ds, new ProjectKey(id), CancellationToken.None));
        }
        finally
        {
            await TestDb.DeleteProjectAsync(ds, id);
        }
    }

    [Fact]
    public async Task MissingProject_ReturnsMessageNamingTheInitCommand()
    {
        await using var ds = await TestDb.TryOpenAsync();
        if (ds is null) return;
        var id = "guard-" + Guid.NewGuid().ToString("N")[..10];

        var message = await ProjectGuard.CheckAsync(ds, new ProjectKey(id), CancellationToken.None);

        Assert.NotNull(message);
        Assert.Contains($"'{id}'", message);
        Assert.Contains($"--mode init --project {id}", message);
    }
}
