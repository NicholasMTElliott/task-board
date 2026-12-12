using System.Text.Json;
using TaskBoard.Worker.Clients;
using TaskBoard.Worker.Models;

namespace TaskBoard.Worker.Tests;

/// <summary>
/// Regression tests that verify prompt files contain required testing guidelines.
/// These read the actual deployed prompt files and assert on key content,
/// catching accidental removal of testing guidance during future edits.
/// </summary>
public class PromptContentTests
{
    private static readonly string RepoRoot = FindRepoRoot();

    [Fact]
    public void SeniorEngineerPrompt_ContainsTestingPhilosophy()
    {
        var content = File.ReadAllText(Path.Combine(RepoRoot, "prompts", "senior_engineer.md"));

        Assert.Contains("Testing Philosophy", content);
        Assert.Contains("contract", content, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Unit tests", content);
        Assert.Contains("Integration tests", content);
        Assert.Contains("requirement", content, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ImplementationPrompt_ContainsTestingRequirements()
    {
        var content = File.ReadAllText(Path.Combine(RepoRoot, "prompts", "states", "ready_for_implementation.md"));

        Assert.Contains("Testing Requirements", content);
        Assert.Contains("business logic", content);
        Assert.Contains("contract", content, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("integration tests", content, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("requirement", content, StringComparison.OrdinalIgnoreCase);
        // References to existing test infrastructure
        Assert.True(
            content.Contains("xUnit") || content.Contains("NSubstitute"),
            "Implementation prompt should reference existing test infrastructure");
    }

    [Fact]
    public void ImplementationPrompt_ContainsPreCompletionChecklist()
    {
        var content = File.ReadAllText(Path.Combine(RepoRoot, "prompts", "states", "ready_for_implementation.md"));

        Assert.Contains("Pre-Completion Checklist", content);
        Assert.Contains("builds successfully", content, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("All tests pass", content);
    }

    [Fact]
    public void QaPrompt_ContainsBlockingVsEnhancementDistinction()
    {
        var content = File.ReadAllText(Path.Combine(RepoRoot, "prompts", "qa.md"));

        Assert.Contains("Blocking", content);
        Assert.Contains("Enhancement", content);
        Assert.True(
            content.Contains("enhance with value") || content.Contains("do not block out of routine"),
            "QA prompt should contain guidance about not blocking for enhancement-level gaps");
    }

    [Fact]
    public void TestPrompt_ContainsBlockingVsEnhancementDistinction()
    {
        var content = File.ReadAllText(Path.Combine(RepoRoot, "prompts", "states", "ready_for_test.md"));

        Assert.Contains("blocking", content, StringComparison.OrdinalIgnoreCase);
        Assert.True(
            content.Contains("enhancement", StringComparison.OrdinalIgnoreCase)
            || content.Contains("recommend", StringComparison.OrdinalIgnoreCase),
            "Test prompt should contain enhancement/recommend language");
    }

    [Fact]
    public void DesignPrompt_RequiresTestingStrategy()
    {
        var content = File.ReadAllText(Path.Combine(RepoRoot, "prompts", "states", "ready_for_design.md"));

        Assert.Contains("testing strategy", content, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void DesignPrompt_ContainsOutputFormatSection()
    {
        var content = File.ReadAllText(Path.Combine(RepoRoot, "prompts", "states", "ready_for_design.md"));

        Assert.Contains("Output Format", content);
        Assert.Contains("Design Review Summary", content);
        // The board shows plain text: no collapsible HTML wrapping.
        Assert.DoesNotContain("<details>", content);
    }

    [Fact]
    public void DesignPrompt_ContainsSummaryPolicy()
    {
        var content = File.ReadAllText(Path.Combine(RepoRoot, "prompts", "states", "ready_for_design.md"));

        Assert.Contains("Key Decisions", content);
        Assert.Contains("Assumptions", content);
        Assert.Contains("Scope", content);
        Assert.Contains("Risk", content);
    }

    /// <summary>
    /// Agents change a card only through <c>section_update</c>; the task file is read-only. No prompt may tell an
    /// agent otherwise, or describe the old managed-description machinery (markers, coerced placeholders).
    /// "placeholder" alone is not forbidden: QA and the gate use it for placeholder code and tests.
    /// </summary>
    [Fact]
    public void NoPrompt_TellsAnAgentToWriteIntoTheTaskFile_OrMentionsDescriptionMarkers()
    {
        var forbidden = new[]
        {
            "into the task file",
            "into this ticket's task file",
            "Use the task file for content",
            "update ONLY the file for this task",
            "edit the task file to change the card",
            "may update the target task file",
            "marker-wrapped",
            "managed description",
            "managed section",
            "coerced to a placeholder",
            "step-" + "section", // built in two parts so the repo-wide proof grep for the old marker stays clean
            "description section",
        };

        var offenders = new List<string>();
        foreach (var file in Directory.EnumerateFiles(Path.Combine(RepoRoot, "prompts"), "*.md", SearchOption.AllDirectories))
        {
            var text = File.ReadAllText(file);
            foreach (var phrase in forbidden)
            {
                if (text.Contains(phrase, StringComparison.OrdinalIgnoreCase))
                    offenders.Add($"{Path.GetRelativePath(RepoRoot, file)}: \"{phrase}\"");
            }
        }

        Assert.True(offenders.Count == 0, "Forbidden wording in prompts:\n" + string.Join("\n", offenders));
    }

    [Fact]
    public void WriterPrompts_TellTheAgentTheTaskFileIsReadOnly_AndOwnerEditsWin()
    {
        foreach (var name in new[] { "senior_engineer.md", "code_reviewer.md", "qa.md", "estimator.md",
                     "specialist_reviewer.md", "senior_specialist_reviewer.md", "board_analyst.md", "researcher.md" })
        {
            var text = File.ReadAllText(Path.Combine(RepoRoot, "prompts", name));
            Assert.Contains("task file is read-only", text, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("section_update", text);
            Assert.Contains("owner may have edited it", text, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void NonWriterPrompts_SayTheyWriteNoCardSection()
    {
        foreach (var name in new[] { "gate_checker.md", "merge_resolver.md", "evaluator.md" })
        {
            var text = File.ReadAllText(Path.Combine(RepoRoot, "prompts", name));
            Assert.Contains("card section", text);
            Assert.Contains("`leave`", text);
        }
    }

    [Fact]
    public void DesignPrompt_PutsTheDesignInSectionUpdate()
    {
        var text = File.ReadAllText(Path.Combine(RepoRoot, "prompts", "states", "ready_for_design.md"));

        Assert.Contains("section_update.content", text);
        Assert.DoesNotContain("<details>", text);
    }

    [Fact]
    public void ReviewPrompts_PutFindingsInSectionUpdate()
    {
        foreach (var name in new[] { "steps/review_related_tickets.md", "steps/review_design_conflicts.md", "steps/code_review.md" })
        {
            var text = File.ReadAllText(Path.Combine(RepoRoot, "prompts", "states", name));
            Assert.Contains("section_update.content", text);
        }
        Assert.Contains("section_update.content",
            File.ReadAllText(Path.Combine(RepoRoot, "prompts", "states", "ready_for_test.md")));
        Assert.Contains("section_update.content",
            File.ReadAllText(Path.Combine(RepoRoot, "prompts", "board_analyst.md")));
    }

    [Fact]
    public void AllWorkflowPromptFiles_Exist()
    {
        var configPath = Path.Combine(RepoRoot, "workflow.classic.json");
        var json = File.ReadAllText(configPath);
        var config = JsonSerializer.Deserialize<WorkflowConfig>(json, new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
        })!;

        var missingFiles = new List<string>();

        foreach (var (stateKey, state) in config.States)
        {
            if (!string.IsNullOrEmpty(state.TaskPromptFile))
            {
                var fullPath = Path.Combine(RepoRoot, state.TaskPromptFile);
                if (!File.Exists(fullPath))
                    missingFiles.Add($"State '{stateKey}' taskPromptFile: {state.TaskPromptFile}");
            }

            if (state.Steps is not null)
            {
                foreach (var step in state.Steps)
                {
                    if (!string.IsNullOrEmpty(step.TaskPromptFile))
                    {
                        var fullPath = Path.Combine(RepoRoot, step.TaskPromptFile);
                        if (!File.Exists(fullPath))
                            missingFiles.Add($"Step '{step.Name}' in state '{stateKey}' taskPromptFile: {step.TaskPromptFile}");
                    }
                }
            }
        }

        foreach (var (roleKey, role) in config.Roles)
        {
            if (!string.IsNullOrEmpty(role.SystemPromptFile))
            {
                var fullPath = Path.Combine(RepoRoot, role.SystemPromptFile);
                if (!File.Exists(fullPath))
                    missingFiles.Add($"Role '{roleKey}' systemPromptFile: {role.SystemPromptFile}");
            }
        }

        Assert.True(missingFiles.Count == 0,
            $"Missing prompt files referenced in workflow.classic.json:\n{string.Join("\n", missingFiles)}");
    }

    [Fact]
    public void BuildUserPrompt_WithComments_IncludesAuthorityHierarchy()
    {
        var context = new AgentExecutionContext(
            TargetCardId: "1",
            TargetCardTitle: "Test",
            WorkspacePath: "/tmp",
            TaskPrompt: "Do the thing",
            SystemPromptFilePath: "/tmp/system.md",
            Model: "claude-sonnet-4-6",
            CommentsFilePath: "/tmp/comments.md");

        var prompt = PromptBuilder.BuildUserPrompt(context, "/tmp/task.md");

        Assert.Contains("Reviewer Directives", prompt);
        Assert.Contains("AUTHORITATIVE", prompt);
        Assert.Contains("Agent History", prompt);
        Assert.Contains("advisory, not authoritative", prompt);
    }

    [Fact]
    public void BuildUserPrompt_WithoutComments_NoAuthoritySection()
    {
        var context = new AgentExecutionContext(
            TargetCardId: "1",
            TargetCardTitle: "Test",
            WorkspacePath: "/tmp",
            TaskPrompt: "Do the thing",
            SystemPromptFilePath: "/tmp/system.md",
            Model: "claude-sonnet-4-6");

        var prompt = PromptBuilder.BuildUserPrompt(context, "/tmp/task.md");

        Assert.DoesNotContain("Reviewer Directives", prompt);
        Assert.DoesNotContain("Agent History", prompt);
    }

    [Fact]
    public void SeniorEngineerPrompt_ContainsAdditionalTicketsGuidance()
    {
        var content = File.ReadAllText(Path.Combine(RepoRoot, "prompts", "senior_engineer.md"));

        Assert.Contains("Additional Tickets", content);
        Assert.Contains("outside the scope", content, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void CodeReviewerPrompt_ContainsAdditionalTicketsGuidance()
    {
        var content = File.ReadAllText(Path.Combine(RepoRoot, "prompts", "code_reviewer.md"));

        Assert.Contains("Additional Tickets", content);
        Assert.Contains("pre-existing bugs", content, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void QaPrompt_ContainsAdditionalTicketsGuidance()
    {
        var content = File.ReadAllText(Path.Combine(RepoRoot, "prompts", "qa.md"));

        Assert.Contains("Additional Tickets", content);
        Assert.Contains("not caused by the current ticket", content, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void StepPromptFiles_DoNotInstructAgentsToUseLegacyMarkers()
    {
        var stepPromptDir = Path.Combine(RepoRoot, "prompts", "states", "steps");
        var offending = Directory.EnumerateFiles(stepPromptDir, "*.md", SearchOption.AllDirectories)
            .Select(path => new { path, content = File.ReadAllText(path) })
            .Where(x =>
                x.content.Contains("agent-step", StringComparison.Ordinal)
                || x.content.Contains("agent-created-ticket", StringComparison.Ordinal))
            .Select(x => Path.GetRelativePath(RepoRoot, x.path))
            .ToList();

        Assert.True(offending.Count == 0,
            "Step prompts must not carry legacy marker instructions:\n"
            + string.Join("\n", offending));
    }

    [Fact]
    public void Prompts_DoNotMentionAiboardLogMarkers()
    {
        // Run output is stored as card events and shown to agents in the comments file's
        // Agent History. No prompt should tell an agent about comment markers.
        var offending = Directory.EnumerateFiles(Path.Combine(RepoRoot, "prompts"), "*.md", SearchOption.AllDirectories)
            .Select(path => new { path, content = File.ReadAllText(path) })
            .Where(x => x.content.Contains("aiboard-log", StringComparison.Ordinal)
                || x.content.Contains("aiboard_log", StringComparison.Ordinal))
            .Select(x => Path.GetRelativePath(RepoRoot, x.path))
            .ToList();

        Assert.True(offending.Count == 0,
            "Prompts must not mention aiboard-log markers:\n" + string.Join("\n", offending));
    }

    [Fact]
    public void ChildGenerationPrompts_PointAtAgentHistoryForDedupe()
    {
        foreach (var name in new[] { "generate_children.md", "generate_required_children.md", "generate_optional_children.md" })
        {
            var content = File.ReadAllText(Path.Combine(RepoRoot, "prompts", "states", "steps", name));
            Assert.Contains("Agent History", content);
            Assert.DoesNotContain("orchestrator also skips", content, StringComparison.OrdinalIgnoreCase);
        }
    }

    private static string FindRepoRoot()
    {
        var dir = AppContext.BaseDirectory;
        while (dir is not null)
        {
            if (Directory.Exists(Path.Combine(dir, ".git")) || File.Exists(Path.Combine(dir, ".git")))
                return dir;
            dir = Directory.GetParent(dir)?.FullName;
        }

        throw new InvalidOperationException(
            $"Could not find repo root (no .git directory) starting from {AppContext.BaseDirectory}");
    }
}
