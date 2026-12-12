using System.Runtime.CompilerServices;
using TaskBoard.Worker.Clients;

namespace TaskBoard.Worker.Tests.Helpers;

/// <summary>
/// The Docker executors refuse to run without a slot source (P3-6, fail closed). Unit tests that drive them with a fake process
/// runner have no docker and no slots, so this one explicit seam lets them run (on the network <c>aiboard-unleased</c>, which does
/// not exist). A test that checks the refusal builds its executor with <c>allowUnleased: false</c>.
/// </summary>
internal static class TestModuleInit
{
    [ModuleInitializer]
    internal static void AllowUnleasedExecutors() => AgentRunProfile.AllowUnleasedForTests = true;
}
