using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Npgsql;
using TaskBoard.Worker.Clients;
using TaskBoard.Board.Events;
using TaskBoard.Worker.Processing;

namespace TaskBoard.Worker.Tests.Processing;

/// <summary>
/// The runners take <see cref="ICardEvents"/> as an optional constructor parameter, so a missing
/// registration would not fail at startup: the whole run log would just vanish. These tests pin
/// the production wiring.
/// </summary>
public class RunLogServicesTests
{
    [Fact]
    public async Task AddRunLog_ResolvesPgCardEvents()
    {
        var services = new ServiceCollection();
        // Created, never opened: resolving PgCardEvents must not touch the database.
        await using var dataSource = NpgsqlDataSource.Create("Host=localhost;Database=unused;Username=unused");
        services.AddSingleton(dataSource);
        services.AddSingleton(Options.Create(new DbBoardOptions { Project = "p" }));
        services.AddRunLog();

        using var provider = services.BuildServiceProvider();

        Assert.IsType<PgCardEvents>(provider.GetRequiredService<ICardEvents>());
    }

    [Fact]
    public void Program_RegistersTheRunLog()
    {
        // Program.cs is top-level code, so the registration can't be resolved in a test. Pin that it
        // calls AddRunLog() and does not register a no-op sink.
        var program = File.ReadAllText(Path.Combine(FindRepoRoot(), "lambda", "src", "TaskBoard.Worker", "Program.cs"));

        Assert.Contains("AddRunLog()", program);
        Assert.DoesNotContain("NullCardEvents", program);
    }

    private static string FindRepoRoot()
    {
        var dir = AppContext.BaseDirectory;
        while (dir is not null)
        {
            if (Directory.Exists(Path.Combine(dir, ".git")) || File.Exists(Path.Combine(dir, ".git")))
                return dir;
            dir = Path.GetDirectoryName(dir);
        }
        throw new InvalidOperationException("Repo root not found.");
    }
}
