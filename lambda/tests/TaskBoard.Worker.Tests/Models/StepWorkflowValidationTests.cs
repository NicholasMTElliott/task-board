using System.Text.Json;
using TaskBoard.Worker.Models;

namespace TaskBoard.Worker.Tests.Models;

/// <summary>Validation of the Phase 2 workflow file and its step flags.</summary>
public class StepWorkflowValidationTests
{
    private static string WorkflowText()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "workflow.steps.json"))) dir = dir.Parent;
        Assert.NotNull(dir);
        return File.ReadAllText(Path.Combine(dir!.FullName, "workflow.steps.json"));
    }

    private static List<string> Validate(string json) =>
        WorkflowConfigValidator.Validate(JsonSerializer.Deserialize<WorkflowConfig>(json,
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase })!);

    [Fact]
    public void StepsWorkflow_IsValid() => Assert.Empty(Validate(WorkflowText()));

    [Fact]
    public void ProducesFixes_WithoutReworkTransition_IsRejected()
    {
        var json = WorkflowText().Replace("\"REWORK\": \"Steps\",", "");
        Assert.Contains(Validate(json), e => e.Contains("no REWORK transition"));
    }

    [Fact]
    public void ProducesContractAndFixes_OnOneStep_IsRejected()
    {
        var json = WorkflowText().Replace("\"producesFixes\": true", "\"producesFixes\": true, \"producesContract\": true");
        Assert.Contains(Validate(json), e => e.Contains("cannot set both"));
    }
}
