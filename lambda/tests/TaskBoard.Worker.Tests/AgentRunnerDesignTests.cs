using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using TaskBoard.Board.Events;
using TaskBoard.Worker.Clients;
using TaskBoard.Worker.Tests.Helpers;
using TaskBoard.Worker.Models;
using TaskBoard.Worker.Processing;
using static TaskBoard.Worker.Tests.Helpers.TestGitHelper;

namespace TaskBoard.Worker.Tests;

/// <summary>
/// Design state-focused tests using StubAgentExecutor with realistic card data.
/// Verifies card body updates, comments, git state, and prompt composition.
/// With "discard" gitBehavior, worktrees are cleaned up after execution,
/// so we verify effects through board client mock interactions.
/// </summary>
public class AgentRunnerDesignTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _worktreeBase;
    private readonly ITaskBoardClient _board;
    private readonly FakeCardEvents _events = new();
    private readonly InMemoryCardSections _sections = new();
    private readonly TaskFileManager _taskFileManager;
    private readonly GitWorkspaceManager _gitWorkspaceManager;
    private readonly WorkflowConfig _workflowConfig;
    private readonly string _defaultBranch;

    private const string DesignListId = "list-design";
    private const string TargetCardId = "card-auth-endpoint";
    private const string BoardId = "board-1";

    private const string WellSpecifiedDescription =
        "Build a REST API endpoint for user registration.\n\n" +
        "Requirements:\n" +
        "- Accept email and password in POST body\n" +
        "- Validate email format\n" +
        "- Hash password with bcrypt\n" +
        "- Store in PostgreSQL users table\n" +
        "- Return JWT token on success\n\n" +
        "Tech stack: Node.js, Express, PostgreSQL";

    private const string VagueDescription = "Make the app faster";

    public AgentRunnerDesignTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "design-tests-" + Guid.NewGuid().ToString("N")[..8]);
        _worktreeBase = _tempDir + "-worktrees";
        Directory.CreateDirectory(_tempDir);
        InitGitRepo(_tempDir);
        _defaultBranch = RunGitSyncWithOutput(_tempDir, "branch", "--show-current");

        _board = Substitute.For<ITaskBoardClient>();
        _taskFileManager = new TaskFileManager(NullLogger<TaskFileManager>.Instance);
        _gitWorkspaceManager = new GitWorkspaceManager(NullLogger<GitWorkspaceManager>.Instance);
        _workflowConfig = BuildDesignWorkflowConfig().Normalised();
    }

    public void Dispose()
    {
        // Clean up worktrees first, then prune, then delete repos
        CleanupDirectory(_worktreeBase);
        try { RunGitSync(_tempDir, "worktree", "prune"); } catch { }
        CleanupDirectory(_tempDir);
    }

    [Fact]
    public async Task Design_Success_UpdatesCardBodyWithDesign()
    {
        var stub = new StubAgentExecutor(NullLogger<StubAgentExecutor>.Instance)
        {
            NextOutcome = AgentOutcome.COMPLETE,
            DesignContent = "### Architecture\nREST endpoint with bcrypt hashing and JWT.\n\n### Data Flow\nPOST /register → validate → hash → insert → sign JWT → return"
        };
        var runner = CreateRunner(stub);
        SetupBoardCards(WellSpecifiedDescription);

        var result = await runner.ExecuteAsync(TargetCardId, BoardId, _tempDir, CancellationToken.None);

        Assert.Equal(AgentOutcome.COMPLETE, result.Outcome);

        // The design is written to the step's card section; the brief is untouched.
        var section = _sections.Get(TargetCardId, "senior_engineer");
        Assert.NotNull(section);
        Assert.Contains("Architecture", section!.Content);
        Assert.Contains("REST endpoint with bcrypt hashing and JWT.", section.Content);

        // Main repo should still be on its original branch (untouched)
        var mainBranch = await _gitWorkspaceManager.GetCurrentBranchAsync(_tempDir, CancellationToken.None);
        Assert.Equal(_defaultBranch, mainBranch);

        // Branch should be cleaned up (discard behavior)
        var existingBranch = await _gitWorkspaceManager.FindBranchByPrefixAsync(
            _tempDir, TargetCardId, CancellationToken.None);
        Assert.Null(existingBranch);
    }

    [Fact]
    public async Task Design_Questions_PostsQuestionsComment()
    {
        var stub = new StubAgentExecutor(NullLogger<StubAgentExecutor>.Instance)
        {
            NextOutcome = AgentOutcome.NEEDS_INFO
        };
        var runner = CreateRunner(stub);
        SetupBoardCards(VagueDescription);

        var result = await runner.ExecuteAsync(TargetCardId, BoardId, _tempDir, CancellationToken.None);

        Assert.Equal(AgentOutcome.NEEDS_INFO, result.Outcome);

        // The step event should contain the questions
        Assert.Single(_events.Added, e => e.CardId == TargetCardId && e.Body.Contains("Questions"));
    }

    [Fact]
    public async Task Design_Error_PostsErrorComment()
    {
        var stub = new StubAgentExecutor(NullLogger<StubAgentExecutor>.Instance)
        {
            NextOutcome = AgentOutcome.ERROR
        };
        var runner = CreateRunner(stub);
        SetupBoardCards(WellSpecifiedDescription);

        var result = await runner.ExecuteAsync(TargetCardId, BoardId, _tempDir, CancellationToken.None);

        Assert.Equal(AgentOutcome.ERROR, result.Outcome);

        // The step event should contain the error info
        Assert.Single(_events.Added, e => e.CardId == TargetCardId && e.Body.Contains("Agent Error"));
    }

    [Fact]
    public async Task Design_PromptContainsTaskNameAndId()
    {
        var capturingExecutor = new CapturingAgentExecutor();
        var runner = CreateRunner(capturingExecutor);
        SetupBoardCards(WellSpecifiedDescription);

        await runner.ExecuteAsync(TargetCardId, BoardId, _tempDir, CancellationToken.None);

        Assert.NotNull(capturingExecutor.CapturedContext);
        Assert.Contains("Build Auth Endpoint", capturingExecutor.CapturedContext!.TaskPrompt);
        Assert.Contains(TargetCardId, capturingExecutor.CapturedContext.TaskPrompt);
        Assert.Contains("system-prompt-senior_engineer.md", capturingExecutor.CapturedContext.SystemPromptFilePath);
        Assert.Equal("opus-4.6", capturingExecutor.CapturedContext.Model);

        // WorkspacePath should be the worktree, not the repo root
        Assert.Contains("-worktrees", capturingExecutor.CapturedContext.WorkspacePath);
        Assert.NotEqual(_tempDir, capturingExecutor.CapturedContext.WorkspacePath);
    }

    private AgentRunner CreateRunner(IAgentExecutor executor)
    {
        return new AgentRunner(
            _board, AgentExecutorResolver.ForSingleExecutor(executor), _taskFileManager, _gitWorkspaceManager,
            _workflowConfig, new StubCrossReferenceResolver(), new AgentIdentity("Agent", "TestMachine"),
            new UpdateFileProcessor(_board, _workflowConfig, new AgentIdentity("Agent", "TestMachine"), NullLogger<UpdateFileProcessor>.Instance),
            NullRunStore.Instance,
            new ImageDownloader(Substitute.For<IHttpClientFactory>(), NullLogger<ImageDownloader>.Instance),
            TaskBoard.Worker.Tests.Helpers.TestTenant.Instance,
            NullLogger<AgentRunner>.Instance,
            cardEvents: _events,
            cardSections: _sections);
    }

    private void SetupBoardCards(string targetDescription)
    {
        _board.GetBoardCardsAsync(BoardId, Arg.Any<CancellationToken>(), Arg.Any<IReadOnlyList<string>?>())
            .Returns(new List<BoardCard>
            {
                new(TargetCardId, "Build Auth Endpoint", targetDescription, DesignListId),
                new("card-other", "Setup CI/CD", "Configure GitHub Actions pipeline", DesignListId),
            });
    }

    private static WorkflowConfig BuildDesignWorkflowConfig()
    {
        return new WorkflowConfig(
            States: new Dictionary<string, WorkflowState>
            {
                [DesignListId] = new("Design", null, "agent_run",
                    null,
                    new Dictionary<string, TransitionTarget>
                    {
                        ["COMPLETE"] = TransitionTarget.ForColumn("list-review"),
                        ["NEEDS_INFO"] = TransitionTarget.ForColumn("list-questions"),
                        ["ERROR"] = TransitionTarget.ForColumn("list-error"),
                    },
                    GitBehavior: "discard",
                    Steps:
                    [
                        new WorkflowStep("senior_engineer", "senior_engineer", TaskPrompt: "You are working on the task {TaskName} ({TaskId}). All project tasks are available in /.aiboard/tasks/ for context. Your job is to update ONLY the file for this task to add a detailed technical design approach."),
                    ]),
            },
            Roles: new Dictionary<string, WorkflowRole>
            {
                ["senior_engineer"] = new("opus-4.6",
                    "You are a Senior Software Engineer. Produce structured Technical Design, identify edge cases, and create implementation breakdowns.",
                    new List<string> { "Technical Design", "Decisions" }),
            });
    }

    private static void InitGitRepo(string path)
    {
        RunGitSync(path, "init");
        RunGitSync(path, "config", "user.email", "test@test.com");
        RunGitSync(path, "config", "user.name", "Test");
        File.WriteAllText(Path.Combine(path, ".gitignore"), ".aiboard/\n");
        File.WriteAllText(Path.Combine(path, ".gitkeep"), "");
        RunGitSync(path, "add", ".");
        RunGitSync(path, "commit", "-m", "initial");
    }

    private static void CleanupDirectory(string path)
    {
        if (!Directory.Exists(path))
            return;

        foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
        {
            var attrs = File.GetAttributes(file);
            if ((attrs & FileAttributes.ReadOnly) != 0)
                File.SetAttributes(file, attrs & ~FileAttributes.ReadOnly);
        }

        Directory.Delete(path, recursive: true);
    }
}

/// <summary>
/// Test double that captures the execution context for assertion,
/// without modifying any files.
/// </summary>
internal sealed class CapturingAgentExecutor : IAgentExecutor
{
    public AgentExecutionContext? CapturedContext { get; private set; }
    public AgentOutcome NextOutcome { get; set; } = AgentOutcome.COMPLETE;

    public Task<AgentResult> ExecuteAsync(AgentExecutionContext context, CancellationToken cancellationToken)
    {
        CapturedContext = context;
        // Don't modify files — just capture and return
        return Task.FromResult(new AgentResult(NextOutcome));
    }
}
