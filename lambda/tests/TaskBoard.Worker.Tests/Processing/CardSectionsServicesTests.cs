using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Npgsql;
using TaskBoard.Board.Sections;
using TaskBoard.Worker.Clients;

namespace TaskBoard.Worker.Tests.Processing;

/// <summary>
/// The runners take <see cref="ICardSections"/> as an optional constructor parameter, so a missing registration
/// would not fail at startup: every agent's section would just be dropped. These tests pin the production wiring.
/// </summary>
public class CardSectionsServicesTests
{
    [Fact]
    public async Task ICardSections_ResolvesToPgCardSections()
    {
        var services = new ServiceCollection();
        // Created, never opened: resolving must not touch the database.
        await using var dataSource = NpgsqlDataSource.Create("Host=localhost;Database=unused;Username=unused");
        services.AddSingleton(dataSource);
        services.AddSingleton(Options.Create(new DbBoardOptions { Project = "p" }));
        services.AddLogging();
        services.AddSingleton<ICardSections, PgCardSections>();

        using var provider = services.BuildServiceProvider();

        Assert.IsType<PgCardSections>(provider.GetRequiredService<ICardSections>());
    }

    [Fact]
    public void Program_RegistersPgCardSections()
    {
        // Program.cs is top-level code, so the registration can't be resolved in a test: pin the line.
        var program = File.ReadAllText(Path.Combine(FindRepoRoot(), "lambda", "src", "TaskBoard.Worker", "Program.cs"));

        Assert.Contains("ICardSections, TaskBoard.Board.Sections.PgCardSections", program);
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
