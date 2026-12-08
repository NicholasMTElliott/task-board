using TaskBoard.Worker.Clients;

namespace TaskBoard.Worker.Tests.Helpers;

/// <summary>Shared <see cref="ProjectKey"/> for unit tests that don't care which project they run in.</summary>
internal static class TestProject
{
    public static readonly ProjectKey Key = new("test");
}
