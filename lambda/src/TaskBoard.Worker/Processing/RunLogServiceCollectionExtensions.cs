using Microsoft.Extensions.DependencyInjection.Extensions;
using TaskBoard.Board.Events;

namespace TaskBoard.Worker.Processing;

public static class RunLogServiceCollectionExtensions
{
    /// <summary>
    /// Registers the run log: step output, gate verdicts and notices are written to <c>card_event</c>
    /// through <see cref="PgCardEvents"/>. Needs an <c>NpgsqlDataSource</c> and
    /// <c>IOptions&lt;DbBoardOptions&gt;</c>. Program.cs calls this; a test resolves it to catch a
    /// missing or wrong registration (the runners take <see cref="ICardEvents"/> as an optional
    /// parameter, so a missing registration would silently drop the whole run log).
    /// </summary>
    public static IServiceCollection AddRunLog(this IServiceCollection services)
    {
        services.TryAddSingleton<ICardEvents, PgCardEvents>();
        return services;
    }
}
