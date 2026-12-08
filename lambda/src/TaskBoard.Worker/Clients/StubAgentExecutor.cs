namespace TaskBoard.Worker.Clients;

public sealed class StubAgentExecutor(ILogger<StubAgentExecutor> logger) : IAgentExecutor
{
    public AgentOutcome NextOutcome { get; set; } = AgentOutcome.COMPLETE;
    public string DesignContent { get; set; } = "## Technical Design\n\nStub technical design produced by agent.";
    public AgentExecutionContext? LastContext { get; private set; }
    public Action<AgentExecutionContext, CancellationToken>? OnExecute { get; set; }

    public async Task<AgentResult> ExecuteAsync(
        AgentExecutionContext context, CancellationToken cancellationToken)
    {
        LastContext = context;
        OnExecute?.Invoke(context, cancellationToken);

        logger.LogInformation("[Stub] Agent executing for card {CardId} in {Workspace}",
            context.TargetCardId, context.WorkspacePath);

        // Phase 2 demo support: contract and step-loop prompts carry a marker so the stub can
        // produce the files a real agent would (contract, code change, evidence, verdict).
        if (NextOutcome == AgentOutcome.COMPLETE && context.TaskPrompt.Contains(ContractPromptMarker))
        {
            await WriteStubContractAsync(context.WorkspacePath, cancellationToken);
            return new AgentResult(AgentOutcome.COMPLETE, "Proposed a 3-step contract.");
        }
        if (NextOutcome == AgentOutcome.COMPLETE && context.TaskPrompt.Contains(ReviewPromptMarker))
            return await WriteStubReviewAsync(context.WorkspacePath, cancellationToken);
        if (NextOutcome == AgentOutcome.COMPLETE && context.TaskPrompt.Contains(StepLoopPromptMarker))
            return await WriteStubStepAsync(context.WorkspacePath, cancellationToken);

        // Simulate agent modifying the target task file
        var taskFilePath = Processing.TaskFileManager.GetTaskFilePath(
            context.WorkspacePath, context.TargetCardId, context.TargetCardTitle);

        if (File.Exists(taskFilePath))
        {
            var existing = await File.ReadAllTextAsync(taskFilePath, cancellationToken);

            var appendContent = NextOutcome switch
            {
                AgentOutcome.COMPLETE => $"\n\n{DesignContent}",
                AgentOutcome.NEEDS_INFO => "\n\n## Questions\n\n- What is the expected scale?\n- Are there existing patterns to follow?",
                AgentOutcome.ERROR => "\n\n## Error\n\nStub error: simulated failure during agent execution.",
                _ => ""
            };

            await File.WriteAllTextAsync(taskFilePath, existing + appendContent, cancellationToken);
        }

        logger.LogInformation("[Stub] Agent complete, outcome={Outcome}", NextOutcome);

        return NextOutcome switch
        {
            AgentOutcome.NEEDS_INFO => new AgentResult(NextOutcome, "Stub needs more info", [
                new AgentQuestion("What is the expected scale?", ["Small", "Medium", "Large"]),
                new AgentQuestion("Are there existing patterns to follow?"),
            ]),
            AgentOutcome.ERROR => new AgentResult(NextOutcome, "Stub error: simulated failure"),
            _ => new AgentResult(NextOutcome, "Stub completed successfully"),
        };
    }

    public const string ContractPromptMarker = "<!-- aiboard:contract -->";
    public const string StepLoopPromptMarker = "<!-- aiboard:step-loop -->";
    public const string ReviewPromptMarker = "<!-- aiboard:review -->";

    /// <summary>First review asks for one fix (F-1); once F-1's file exists the review passes.</summary>
    private static async Task<AgentResult> WriteStubReviewAsync(string workspace, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.Combine(workspace, ".aiboard"));
        var fixed1 = File.Exists(Path.Combine(workspace, "stub-steps", "F-1.txt"));
        var json = fixed1
            ? """{ "fixes": [] }"""
            : """
              { "fixes": [ { "title": "Add the review fix file", "doneCriteria": ["shall create stub-steps/F-1.txt"],
                             "check": "test -f stub-steps/F-1.txt", "proof": "Note describing the fix", "needsOwner": false } ] }
              """;
        await File.WriteAllTextAsync(Path.Combine(workspace, ".aiboard", "fixes.json"), json, ct);
        return new AgentResult(AgentOutcome.COMPLETE, fixed1 ? "No problems found." : "Found 1 problem.");
    }

    // 1×1 PNG, enough to exercise the image evidence path.
    private static readonly byte[] TinyPng = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNkYPhfDwAChwGA60e6kgAAAABJRU5ErkJggg==");

    private static async Task WriteStubContractAsync(string workspace, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.Combine(workspace, ".aiboard"));
        const string contract = """
            {
              "steps": [
                { "title": "Add the greeting file", "doneCriteria": ["shall create stub-steps/1.txt"],
                  "check": "test -f stub-steps/1.txt", "proof": "Screenshot of the greeting", "needsOwner": false },
                { "title": "Add the farewell file", "doneCriteria": ["shall create stub-steps/2.txt", "shall mention the attempt number"],
                  "check": "test -f stub-steps/2.txt", "proof": "Note describing the file", "needsOwner": true },
                { "title": "Add the summary file", "doneCriteria": ["shall create stub-steps/3.txt"],
                  "check": "test -f stub-steps/3.txt", "proof": "Check output", "needsOwner": false }
              ]
            }
            """;
        await File.WriteAllTextAsync(Path.Combine(workspace, ".aiboard", "contract.json"), contract, ct);
    }

    private static async Task<AgentResult> WriteStubStepAsync(string workspace, CancellationToken ct)
    {
        var specPath = Path.Combine(workspace, ".aiboard", "step.json");
        using var spec = System.Text.Json.JsonDocument.Parse(await File.ReadAllTextAsync(specPath, ct));
        var label = spec.RootElement.GetProperty("label").GetString()!;
        var attempt = spec.RootElement.GetProperty("attempt").GetInt32();
        var note = spec.RootElement.TryGetProperty("ownerNote", out var n) && n.ValueKind == System.Text.Json.JsonValueKind.String ? n.GetString() : null;

        Directory.CreateDirectory(Path.Combine(workspace, "stub-steps"));
        await File.WriteAllTextAsync(Path.Combine(workspace, "stub-steps", $"{label}.txt"),
            $"Step {label}, attempt {attempt}.\n" + (note is null ? "" : $"Owner asked: {note}\n"), ct);

        var evidence = Path.Combine(workspace, ".aiboard", "evidence");
        Directory.CreateDirectory(evidence);
        await File.WriteAllBytesAsync(Path.Combine(evidence, "shot.png"), TinyPng, ct);
        await File.WriteAllTextAsync(Path.Combine(evidence, "note.md"),
            $"Wrote `stub-steps/{label}.txt` on attempt {attempt}.", ct);
        await File.WriteAllTextAsync(Path.Combine(evidence, "manifest.json"), """
            { "items": [
              { "file": "shot.png", "caption": "The new file in the editor", "criterion": 0 },
              { "file": "note.md", "caption": "What changed", "criterion": 0 }
            ] }
            """, ct);

        var verdict = note is null ? $"Step {label} done: added stub-steps/{label}.txt." : $"Step {label} redone as asked: {note}";
        await File.WriteAllTextAsync(Path.Combine(workspace, ".aiboard", "step-result.json"),
            System.Text.Json.JsonSerializer.Serialize(new { verdict, callouts = new[] { new { level = "NOTE", text = "Stub agent: no real work." } } }), ct);
        return new AgentResult(AgentOutcome.COMPLETE, verdict);
    }
}
