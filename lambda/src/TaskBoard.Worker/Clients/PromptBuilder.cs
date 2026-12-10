using System.Text;

namespace TaskBoard.Worker.Clients;

/// <summary>
/// Shared prompt section builder for agent executors.
/// Ensures quality gates, outcome rules, and context sections stay in sync
/// between the Docker Claude, Codex and Qwen executors.
/// </summary>
internal static class PromptBuilder
{
    /// <summary>
    /// The user prompt piped to the Claude CLI: the task prompt, a rule, then the shared sections.
    /// </summary>
    internal static string BuildUserPrompt(AgentExecutionContext context, string taskFilePath)
    {
        var sb = new StringBuilder();
        sb.AppendLine(context.TaskPrompt);
        sb.AppendLine();
        sb.AppendLine("---");
        sb.AppendLine();
        AppendSharedSections(sb, context, taskFilePath);
        return sb.ToString();
    }

    /// <summary>
    /// How to ask the owner a question. The owner reads these on a phone between other things, so each
    /// question must stand on its own and lead with the decision.
    /// </summary>
    internal static void AppendAskingTheOwner(StringBuilder sb)
    {
        sb.AppendLine("## Asking the Owner");
        sb.AppendLine();
        sb.AppendLine("When you return NEEDS_INFO, write each question as a decision the owner can make in under a minute:");
        sb.AppendLine("- `question`: one sentence, ending with a question mark. The decision itself, not background.");
        sb.AppendLine("- `header`: 1-3 words naming the topic (for example \"Database\", \"Auth flow\").");
        sb.AppendLine("- `context`: 2-4 short sentences: what you were doing, what you found, why you cannot decide alone. Plain words; no jargon the owner has not used.");
        sb.AppendLine("- `evidence`: files you saved under `.aiboard/evidence/` that show the problem (screenshot, short log, markdown note), each with a `caption` saying what it shows. Optional but strongly preferred.");
        sb.AppendLine("- `options`: 2-4 real choices. Each has a short `label`, a one-line `description`, `pros` and `cons` (short phrases), and `ramifications` (what happens next if chosen: extra work, risk, what it rules out). Put your recommended option first and set `recommended: true` on it only.");
        sb.AppendLine("- `multiSelect`: true only when several options can be chosen together.");
        sb.AppendLine("- The owner can always type their own answer instead, so do not add an \"Other\" option.");
        sb.AppendLine("- Ask at most 4 questions per run. Ask only what you cannot reasonably decide yourself.");
        sb.AppendLine();
    }

    /// <summary>
    /// Appends the shared tail sections to <paramref name="sb"/>:
    /// Instructions, Prior Conversation (when present), Quality Gates, and Outcome Rules.
    /// </summary>
    internal static void AppendSharedSections(
        StringBuilder sb, AgentExecutionContext context, string taskFilePath)
    {
        sb.AppendLine("## Instructions");
        sb.AppendLine();
        sb.AppendLine($"- The target task file is at: {taskFilePath}");
        sb.AppendLine("- The task file is READ-ONLY. Your section changes only through `section_update`.");
        sb.AppendLine("- All project tasks are in the .aiboard/tasks/ directory for context.");
        sb.AppendLine("- If the task file contains `( local image: path )` markers next to image references, "
            + "those images have been downloaded to the workspace for your viewing. "
            + "Use the Read tool on each local image path to view it — images may contain screenshots, "
            + "mockups, or diagrams that are critical to understanding requirements. "
            + "Always view referenced images before starting work.");

        if (context.CommentsFilePath is not null)
        {
            sb.AppendLine();
            sb.AppendLine("## Prior Conversation");
            sb.AppendLine();
            sb.AppendLine($"There is a conversation history file for this task at: {context.CommentsFilePath}.");
            sb.AppendLine();
            sb.AppendLine("This file has two sections:");
            sb.AppendLine("- **Reviewer Directives** — Comments from the human project operator. "
                + "These are AUTHORITATIVE. If a reviewer directive conflicts with any prior agent "
                + "recommendation or assumption, the reviewer directive takes precedence. "
                + "Always read and address reviewer directives before proceeding with your task.");
            sb.AppendLine("- **Agent History** — Output from prior agent runs (design documents, code "
                + "reviews, test results, gate checks). Use this for context about prior work, "
                + "but treat it as advisory, not authoritative.");
            sb.AppendLine();
            sb.AppendLine("**Read this file before starting work.** It is READ-ONLY — do not modify it.");
            sb.AppendLine();
        }

        sb.AppendLine("## Quality Gates");
        sb.AppendLine();
        sb.AppendLine("These are mandatory requirements. Do NOT return COMPLETE if any gate fails:");
        sb.AppendLine("- The project MUST build successfully.");
        sb.AppendLine("- All existing tests MUST pass.");
        sb.AppendLine("- New features MUST have test coverage that proves the requirements are met.");
        sb.AppendLine("- ALL requirements in the ticket description MUST be addressed — both the literal text and the spirit/intent.");
        sb.AppendLine();
        sb.AppendLine("## Outcome Rules");
        sb.AppendLine();
        sb.AppendLine("- **COMPLETE**: All quality gates pass and the work is fully done. Use this ONLY when there are zero blocking issues.");
        sb.AppendLine("- **NEEDS_INFO**: Any quality gate fails, any requirement is unmet, or you need answers before proceeding. Describe each issue as a question in the questions array with recommendations for resolution.");
        sb.AppendLine("- **ERROR**: Something went wrong that prevents you from doing the work at all (e.g. missing files, broken environment). Describe the issue in the detail field.");
        sb.AppendLine("- Always include a summary in the detail field of your structured response, regardless of outcome. This summary is posted as a comment on the ticket.");
        sb.AppendLine("- Format the detail field as GitHub-flavored markdown. Use headings, tables, bullet points, and code blocks as appropriate. This content is rendered directly on the card.");
        sb.AppendLine();
        AppendAskingTheOwner(sb);
        sb.AppendLine("## Creating Additional Tickets and Cross-Card Comments");
        sb.AppendLine();
        sb.AppendLine("You can request creation of new tickets or post comments on other tickets by creating files in the `.aiboard/updates/` directory.");
        sb.AppendLine();
        sb.AppendLine("### Creating a new ticket");
        sb.AppendLine();
        sb.AppendLine("Create a file named `new-{slug}.md` in `.aiboard/updates/` where `{slug}` is a short, descriptive, URL-safe identifier:");
        sb.AppendLine();
        sb.AppendLine("```markdown");
        sb.AppendLine("---");
        sb.AppendLine("title: Short descriptive title");
        sb.AppendLine("---");
        sb.AppendLine();
        sb.AppendLine("Detailed description...");
        sb.AppendLine("```");
        sb.AppendLine();
        sb.AppendLine("Create new tickets for:");
        sb.AppendLine("- Bugs discovered that are unrelated to the current work");
        sb.AppendLine("- Bugs or defects from this work that are not blocking and will not be fixed here");
        sb.AppendLine("- Work that could be part of this ticket but is deferred or blocked");
        sb.AppendLine("- Additional tickets requested by human reviewers in the conversation history");
        sb.AppendLine();
        sb.AppendLine("### Commenting on another ticket");
        sb.AppendLine();
        sb.AppendLine("Create a file named `{cardId}-comment.md` in `.aiboard/updates/` where `{cardId}` is the card number. The file content is the comment body in markdown.");
        sb.AppendLine();
        sb.AppendLine("### Deduplication");
        sb.AppendLine();
        sb.AppendLine("Before creating a `new-{slug}.md` file, check the earlier run output in the comments file (when one exists) for tickets already created (lines like `Created #N — Title`). If a ticket with that slug has already been created, do not create it again.");
    }
}
