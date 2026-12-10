using TaskBoard.Worker.Clients;

namespace TaskBoard.Worker.Tests;

public class AgentOutputParserTests
{
    // ──────────────────────────────────────────────────────────────────────────
    // ParseResult
    // ──────────────────────────────────────────────────────────────────────────

    [Fact]
    public void ParseResult_StructuredQuestion_ReadsDecisionFields_ButNeverMoveTo()
    {
        var json = """
            {"structured_output":{"outcome":"NEEDS_INFO","questions":[{
              "question":"Which database?","header":"Database","context":"Two options fit.","multiSelect":false,
              "evidence":[{"file":"db.png","caption":"Current setup"},{"caption":"no file"}],
              "options":[
                {"label":"Postgres","description":"Existing DB","pros":["Running"," "],"cons":["Needs Docker"],"ramifications":"Adds a migration","recommended":true,"moveTo":"Done"},
                {"label":""},
                {"label":"SQLite"}
              ]}]}}
            """;

        var q = Assert.Single(AgentOutputParser.ParseResult(json).Questions!);
        Assert.Equal(("Which database?", "Database", "Two options fit.", false), (q.Question, q.Header, q.Context, q.MultiSelect));
        Assert.Equal([new QuestionEvidenceRef("db.png", "Current setup")], q.Evidence!);
        Assert.Equal(["Postgres", "SQLite"], q.Options!.Select(o => o.Label));
        var pg = q.Options![0];
        Assert.Equal(["Running"], pg.Pros!);
        Assert.Equal(["Needs Docker"], pg.Cons!);
        Assert.Equal(("Adds a migration", true), (pg.Ramifications, pg.Recommended));
        Assert.Null(pg.MoveTo); // agents never choose card transitions
    }

    [Fact]
    public void ParseResult_LegacyRecommendations_BecomeOptions()
    {
        var json = """{"structured_output":{"outcome":"NEEDS_INFO","questions":[{"question":"Scale?","recommendations":["Small","Large"]}]}}""";
        var q = Assert.Single(AgentOutputParser.ParseResult(json).Questions!);
        Assert.Null(q.Options);
        Assert.Equal(["Small", "Large"], q.EffectiveOptions.Select(o => o.Label));
    }

    [Fact]
    public void ParseResult_StructuredOutput_Complete()
    {
        var json = """{"structured_output":{"outcome":"COMPLETE","detail":"Done"}}""";

        var result = AgentOutputParser.ParseResult(json);

        Assert.Equal(AgentOutcome.COMPLETE, result.Outcome);
        Assert.Equal("Done", result.Detail);
    }

    [Fact]
    public void ParseResult_StructuredOutput_NeedsInfo_WithQuestions()
    {
        var json = """
            {
              "structured_output": {
                "outcome": "NEEDS_INFO",
                "questions": [
                  {"question": "Which module?", "recommendations": ["Auth", "API"]},
                  {"question": "Deadline?"}
                ]
              }
            }
            """;

        var result = AgentOutputParser.ParseResult(json);

        Assert.Equal(AgentOutcome.NEEDS_INFO, result.Outcome);
        Assert.NotNull(result.Questions);
        Assert.Equal(2, result.Questions!.Count);
        Assert.Equal("Which module?", result.Questions[0].Question);
        Assert.Equal(2, result.Questions[0].Recommendations!.Count);
        Assert.Null(result.Questions[1].Recommendations);
    }

    [Fact]
    public void ParseResult_StructuredOutput_RequestedSteps()
    {
        var json = """{"structured_output":{"outcome":"COMPLETE","requestedSteps":["security_review"]}}""";

        var result = AgentOutputParser.ParseResult(json);

        Assert.NotNull(result.RequestedSteps);
        Assert.Single(result.RequestedSteps!);
        Assert.Equal("security_review", result.RequestedSteps[0]);
    }

    [Fact]
    public void ParseResult_ResultField_FallsBackToKeywords()
    {
        var json = """{"result":"The task is COMPLETE."}""";

        var result = AgentOutputParser.ParseResult(json);

        Assert.Equal(AgentOutcome.COMPLETE, result.Outcome);
    }

    [Fact]
    public void ParseResult_OutputField_String()
    {
        var json = """{"output":"NEEDS_INFO: missing context"}""";

        var result = AgentOutputParser.ParseResult(json);

        Assert.Equal(AgentOutcome.NEEDS_INFO, result.Outcome);
    }

    [Fact]
    public void ParseResult_RawText_KeywordMatch()
    {
        Assert.Equal(AgentOutcome.COMPLETE, AgentOutputParser.ParseResult("COMPLETE").Outcome);
        Assert.Equal(AgentOutcome.NEEDS_INFO, AgentOutputParser.ParseResult("NEEDS_INFO").Outcome);
        Assert.Equal(AgentOutcome.ERROR, AgentOutputParser.ParseResult("something unknown").Outcome);
    }

    [Fact]
    public void ParseResult_BackwardCompat_Success()
    {
        var json = """{"structured_output":{"outcome":"SUCCESS"}}""";
        Assert.Equal(AgentOutcome.COMPLETE, AgentOutputParser.ParseResult(json).Outcome);
    }

    [Fact]
    public void ParseResult_BackwardCompat_Questions()
    {
        var json = """{"structured_output":{"outcome":"QUESTIONS"}}""";
        Assert.Equal(AgentOutcome.NEEDS_INFO, AgentOutputParser.ParseResult(json).Outcome);
    }

    [Fact]
    public void ParseResult_EmptyString_ReturnsError()
    {
        Assert.Equal(AgentOutcome.ERROR, AgentOutputParser.ParseResult("").Outcome);
    }

    [Fact]
    public void ParseResult_CaseInsensitive()
    {
        var json = """{"structured_output":{"outcome":"complete"}}""";
        Assert.Equal(AgentOutcome.COMPLETE, AgentOutputParser.ParseResult(json).Outcome);
    }

    // ──────────────────────────────────────────────────────────────────────────
    // section_update parsing + raw-JSON capture (rerun redesign / Finding 7)
    //
    // The parser produces both a typed SectionUpdate (consumed by
    // SectionContent) AND the raw JSON of the section_update object
    // (persisted to step_result.section_update_json for replay/debugging).
    // The raw form must round-trip the agent's bytes — including any extra
    // fields beyond the typed schema — so future replay tooling can
    // reconstruct exactly what the agent emitted.
    // ──────────────────────────────────────────────────────────────────────────

    [Fact]
    public void ParseResult_SectionUpdate_PopulatesTypedAndRawJson()
    {
        var json = """
            {
              "structured_output": {
                "outcome": "COMPLETE",
                "section_update": {
                  "strategy": "replace",
                  "content": "## Technical Design\nUse Postgres.",
                  "open_questions": ["What scale?"],
                  "resolved_decisions": ["Postgres over MySQL"]
                }
              }
            }
            """;

        var result = AgentOutputParser.ParseResult(json);

        Assert.NotNull(result.Section);
        Assert.Equal(SectionUpdateStrategy.Replace, result.Section!.Strategy);
        Assert.Equal("## Technical Design\nUse Postgres.", result.Section.Content);
        Assert.Equal(["What scale?"], result.Section.OpenQuestions);
        Assert.Equal(["Postgres over MySQL"], result.Section.ResolvedDecisions);

        Assert.NotNull(result.SectionUpdateJson);
        // Raw JSON should parse back to the same shape; typed strategy must
        // round-trip and content must be byte-identical.
        var roundTripped = System.Text.Json.JsonDocument.Parse(result.SectionUpdateJson!);
        Assert.Equal("replace", roundTripped.RootElement.GetProperty("strategy").GetString());
        Assert.Equal("## Technical Design\nUse Postgres.",
            roundTripped.RootElement.GetProperty("content").GetString());
    }

    [Fact]
    public void ParseResult_NoSectionUpdate_LeavesBothNull()
    {
        // Legacy roles / gates / evaluators don't supply section_update.
        // Both the typed and raw fields stay null so persistence sites
        // can use null as the "no directive" sentinel.
        var json = """{"structured_output":{"outcome":"COMPLETE","detail":"ok"}}""";

        var result = AgentOutputParser.ParseResult(json);

        Assert.Null(result.Section);
        Assert.Null(result.SectionUpdateJson);
    }

    [Fact]
    public void ParseResult_SectionUpdate_LeaveStrategy_RawJsonStillCaptured()
    {
        // strategy=leave is the agent saying "no description change for this
        // step." The typed Section is still produced (so SectionContent
        // sees the directive), and the raw JSON is captured for the audit
        // trail. Without this we'd lose evidence that the agent considered
        // the section and explicitly chose not to change it.
        var json = """
            {
              "structured_output": {
                "outcome": "COMPLETE",
                "section_update": { "strategy": "leave" }
              }
            }
            """;

        var result = AgentOutputParser.ParseResult(json);

        Assert.NotNull(result.Section);
        Assert.Equal(SectionUpdateStrategy.Leave, result.Section!.Strategy);
        Assert.NotNull(result.SectionUpdateJson);
        Assert.Contains("leave", result.SectionUpdateJson, StringComparison.Ordinal);
    }

    [Fact]
    public void ParseResult_SectionUpdate_MalformedStrategy_BothNull()
    {
        // Unknown strategy value → ParseSectionUpdate returns null, and the
        // raw JSON should NOT be captured (the directive is uninterpretable;
        // persisting the raw bytes would mislead a replay reader into
        // thinking we successfully extracted something).
        var json = """
            {
              "structured_output": {
                "outcome": "COMPLETE",
                "section_update": { "strategy": "shred" }
              }
            }
            """;

        var result = AgentOutputParser.ParseResult(json);

        Assert.Null(result.Section);
        Assert.Null(result.SectionUpdateJson);
    }

    [Fact]
    public void ParseResult_SectionUpdate_PreservesExtraFields()
    {
        // Agents sometimes emit fields beyond the typed contract (e.g. a
        // future version adds a `confidence` score). The typed parser
        // ignores the extra fields, but the raw JSON capture preserves
        // them so replay/debug consumers see exactly what came over the
        // wire — which is the whole point of having a separate column.
        var json = """
            {
              "structured_output": {
                "outcome": "COMPLETE",
                "section_update": {
                  "strategy": "replace",
                  "content": "body",
                  "confidence": 0.87,
                  "_internal_marker": "abc123"
                }
              }
            }
            """;

        var result = AgentOutputParser.ParseResult(json);

        Assert.NotNull(result.SectionUpdateJson);
        Assert.Contains("confidence", result.SectionUpdateJson, StringComparison.Ordinal);
        Assert.Contains("_internal_marker", result.SectionUpdateJson, StringComparison.Ordinal);
        Assert.Contains("abc123", result.SectionUpdateJson, StringComparison.Ordinal);
    }

    // ──────────────────────────────────────────────────────────────────────────
    // StripMarkdownFences
    // ──────────────────────────────────────────────────────────────────────────

    [Fact]
    public void StripMarkdownFences_NoFences_ReturnsInput()
    {
        Assert.Equal("hello", AgentOutputParser.StripMarkdownFences("hello"));
    }

    [Fact]
    public void StripMarkdownFences_WithFences_StripsThemAndTrims()
    {
        var input = "```json\n{\"outcome\":\"COMPLETE\"}\n```";
        Assert.Equal("{\"outcome\":\"COMPLETE\"}", AgentOutputParser.StripMarkdownFences(input));
    }

    [Fact]
    public void StripMarkdownFences_FenceOnly_ReturnsOriginal()
    {
        Assert.Equal("```", AgentOutputParser.StripMarkdownFences("```"));
    }

    // ──────────────────────────────────────────────────────────────────────────
    // MinifyJson
    // ──────────────────────────────────────────────────────────────────────────

    [Fact]
    public void MinifyJson_RemovesWhitespace()
    {
        var input = """
            {
              "key": "value"
            }
            """;

        var result = AgentOutputParser.MinifyJson(input);

        Assert.Equal("""{"key":"value"}""", result);
    }

    // ──────────────────────────────────────────────────────────────────────────
    // ParseQuestions edge cases
    // ──────────────────────────────────────────────────────────────────────────

    [Fact]
    public void ParseResult_EmptyQuestionsArray_ReturnsNullQuestions()
    {
        var json = """{"structured_output":{"outcome":"COMPLETE","questions":[]}}""";
        var result = AgentOutputParser.ParseResult(json);
        Assert.Null(result.Questions);
    }

    [Fact]
    public void ParseResult_EmptyRequestedSteps_ReturnsNull()
    {
        var json = """{"structured_output":{"outcome":"COMPLETE","requestedSteps":[]}}""";
        var result = AgentOutputParser.ParseResult(json);
        Assert.Null(result.RequestedSteps);
    }

    [Fact]
    public void ParseResult_MarkdownFencedJson_Parses()
    {
        var text = "```json\n{\"outcome\":\"ERROR\"}\n```";
        Assert.Equal(AgentOutcome.ERROR, AgentOutputParser.ParseResult(text).Outcome);
    }

    // ──────────────────────────────────────────────────────────────────────────
    // ParseResult — evaluator-specific fields (winner_index, scores)
    // ──────────────────────────────────────────────────────────────────────────

    [Fact]
    public void ParseResult_StructuredOutputWithWinnerIndex_PopulatesWinnerIndex()
    {
        // v0.0.18: when the model fills winner_index in the schema response,
        // capture it on AgentResult so ParseEvaluatorVerdict doesn't have to
        // re-parse the detail markdown for it. Closes the v0.0.16/17 gap where
        // schema-conformant responses lost their winner to a markdown-only
        // ParseEvaluatorVerdict path.
        var json = """{"structured_output":{"outcome":"COMPLETE","detail":"Done","winner_index":2}}""";
        var result = AgentOutputParser.ParseResult(json);
        Assert.Equal(AgentOutcome.COMPLETE, result.Outcome);
        Assert.Equal(2, result.WinnerIndex);
    }

    [Fact]
    public void ParseResult_StructuredOutputWithNullWinnerIndex_LeavesWinnerIndexNull()
    {
        // The OpenAI evaluator schema variant types winner_index as
        // ["integer", "null"] — both must round-trip cleanly.
        var json = """{"structured_output":{"outcome":"NEEDS_INFO","detail":"q","winner_index":null}}""";
        var result = AgentOutputParser.ParseResult(json);
        Assert.Null(result.WinnerIndex);
    }

    [Fact]
    public void ParseResult_StructuredOutputWithoutWinnerIndex_LeavesWinnerIndexNull()
    {
        var json = """{"structured_output":{"outcome":"COMPLETE","detail":"Done"}}""";
        var result = AgentOutputParser.ParseResult(json);
        Assert.Null(result.WinnerIndex);
    }

    [Fact]
    public void ParseResult_StructuredOutputWithScores_PopulatesScores()
    {
        var json = """
            {"structured_output":{"outcome":"COMPLETE","winner_index":1,"scores":[
                {"index":0,"score":6.5,"reasoning":"good but generic"},
                {"index":1,"score":8,"reasoning":"clear winner"}
            ]}}
            """;
        var result = AgentOutputParser.ParseResult(json);
        Assert.NotNull(result.Scores);
        Assert.Equal(2, result.Scores!.Count);
        Assert.Equal(0, result.Scores[0].Index);
        Assert.Equal(6.5m, result.Scores[0].Score);
        Assert.Equal("good but generic", result.Scores[0].Reasoning);
        Assert.Equal(1, result.Scores[1].Index);
        Assert.Equal(8m, result.Scores[1].Score);
    }

    [Fact]
    public void ParseResult_ScoresOutsideRange_DroppedToNullKeepReasoning()
    {
        // Sanitisation: scores outside [0, 10] are dropped to null so they
        // don't pollute v_provider_role_metrics.avg_quality_score; reasoning
        // is preserved either way (the absence of a score is itself useful data).
        var json = """
            {"structured_output":{"outcome":"COMPLETE","scores":[
                {"index":0,"score":15,"reasoning":"out of range high"},
                {"index":1,"score":-2,"reasoning":"out of range low"}
            ]}}
            """;
        var result = AgentOutputParser.ParseResult(json);
        Assert.NotNull(result.Scores);
        Assert.Equal(2, result.Scores!.Count);
        Assert.Null(result.Scores[0].Score);
        Assert.Equal("out of range high", result.Scores[0].Reasoning);
        Assert.Null(result.Scores[1].Score);
    }

    [Fact]
    public void ParseResult_DuplicateScoreIndices_LastWriteWins()
    {
        // If the evaluator emits two entries with the same index (revision
        // after second thought), keep the last occurrence so the final answer
        // wins. Mirrors the existing ParseEvaluatorVerdict behaviour for the
        // detail-extraction path.
        var json = """
            {"structured_output":{"outcome":"COMPLETE","scores":[
                {"index":0,"score":3,"reasoning":"first take"},
                {"index":0,"score":7,"reasoning":"on reflection"}
            ]}}
            """;
        var result = AgentOutputParser.ParseResult(json);
        Assert.NotNull(result.Scores);
        Assert.Single(result.Scores!);
        Assert.Equal(7m, result.Scores![0].Score);
        Assert.Equal("on reflection", result.Scores[0].Reasoning);
    }

    // ──────────────────────────────────────────────────────────────────────────
    // Usage parsing (V22 — token + cost capture from the result event wrapper)
    // ──────────────────────────────────────────────────────────────────────────

    [Fact]
    public void ParseResult_ClaudeStreamShape_PopulatesUsageAndCost()
    {
        // Claude `--output-format stream-json` final result event puts usage and
        // total_cost_usd on the wrapper next to structured_output. Parse extracts
        // both onto AgentResult.Usage so the executor doesn't need to.
        var json = """
            {
              "type": "result",
              "structured_output": {"outcome": "COMPLETE", "detail": "Done"},
              "usage": {
                "input_tokens": 1234,
                "output_tokens": 56,
                "cache_read_input_tokens": 200,
                "cache_creation_input_tokens": 100
              },
              "total_cost_usd": 0.0234
            }
            """;
        var result = AgentOutputParser.ParseResult(json);

        Assert.NotNull(result.Usage);
        Assert.Equal(1234, result.Usage!.InputTokens);
        Assert.Equal(56, result.Usage.OutputTokens);
        Assert.Equal(200, result.Usage.CacheReadTokens);
        Assert.Equal(100, result.Usage.CacheCreationTokens);
        Assert.Equal(0.0234m, result.Usage.CostUsd);
    }

    [Fact]
    public void ParseResult_NoUsageBlock_LeavesUsageNull()
    {
        // A bare structured_output (e.g. local-LLM proxy that strips usage)
        // should leave Usage null so callers can distinguish "not reported"
        // from "reported zero."
        var json = """{"structured_output":{"outcome":"COMPLETE"}}""";
        var result = AgentOutputParser.ParseResult(json);
        Assert.Null(result.Usage);
    }

    [Fact]
    public void ParseResult_UsageWithoutCost_PopulatesTokensAndLeavesCostNull()
    {
        // Codex (ChatGPT subscription) and local llama.cpp typically report
        // tokens but no cost. Cost stays null without forcing tokens to null.
        var json = """
            {"structured_output":{"outcome":"COMPLETE"},"usage":{"input_tokens":42,"output_tokens":7}}
            """;
        var result = AgentOutputParser.ParseResult(json);
        Assert.NotNull(result.Usage);
        Assert.Equal(42, result.Usage!.InputTokens);
        Assert.Equal(7, result.Usage.OutputTokens);
        Assert.Null(result.Usage.CostUsd);
        Assert.Null(result.Usage.CacheReadTokens);
        Assert.Null(result.Usage.CacheCreationTokens);
    }

    // ── Ported from the removed host Claude executor tests (P3-1b) ───────────

    private static readonly Microsoft.Extensions.Logging.ILogger Logger =
        Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;

    [Fact]
    public void ParseResult_NullOutcomeInStructuredOutput_ReturnsError()
    {
        var json = """{"structured_output":{"outcome":null}}""";

        var result = AgentOutputParser.ParseResult(json);

        Assert.Equal(AgentOutcome.ERROR, result.Outcome);
    }

    [Fact]
    public void ParseResult_NonStringRequestedSteps_AreFiltered()
    {
        var json = """
            {"structured_output":{"outcome":"COMPLETE","requestedSteps":["security_audit",42,null,"performance_review"]}}
            """;

        var result = AgentOutputParser.ParseResult(json);

        Assert.NotNull(result.RequestedSteps);
        Assert.Equal(["security_audit", "performance_review"], result.RequestedSteps);
    }

    [Fact]
    public void ParseResult_WithoutRequestedSteps_ReturnsNull()
    {
        var json = """{"structured_output":{"outcome":"COMPLETE","detail":"Done."}}""";

        Assert.Null(AgentOutputParser.ParseResult(json).RequestedSteps);
    }

    [Fact]
    public void ParseStreamOutput_ExtractsResultAndConversation()
    {
        var stdout = string.Join("\n",
            """{"type":"system","content":"You are..."}""",
            """{"type":"assistant","message":{"content":[{"type":"text","text":"I will analyze the codebase."}]}}""",
            """{"type":"assistant","message":{"content":[{"type":"text","text":"Based on my analysis, the design looks good."}]}}""",
            """{"type":"result","result":"done","structured_output":{"outcome":"COMPLETE","detail":"All good"}}""");

        var (resultJson, conversationLog) = AgentOutputParser.ParseStreamOutput(stdout, Logger);

        Assert.NotNull(resultJson);
        Assert.Contains("structured_output", resultJson);
        Assert.Contains("I will analyze the codebase.", conversationLog);
        Assert.Contains("Based on my analysis", conversationLog);
    }

    [Fact]
    public void ParseStreamOutput_NoAssistantMessages_EmptyLog()
    {
        var stdout = """{"type":"result","result":"done","structured_output":{"outcome":"COMPLETE"}}""";

        var (resultJson, conversationLog) = AgentOutputParser.ParseStreamOutput(stdout, Logger);

        Assert.NotNull(resultJson);
        Assert.Empty(conversationLog);
    }

    [Fact]
    public void ParseStreamOutput_MalformedLines_SkippedAndLogKept()
    {
        var stdout = string.Join("\n",
            "not json at all",
            """{"type":"assistant","message":{"content":[{"type":"text","text":"Hello"}]}}""",
            "{broken json",
            """{"type":"result","structured_output":{"outcome":"NEEDS_INFO"}}""");

        var (resultJson, conversationLog) = AgentOutputParser.ParseStreamOutput(stdout, Logger);

        Assert.NotNull(resultJson);
        Assert.Contains("Hello", conversationLog);
    }

    [Fact]
    public void ParseStreamOutput_NoResultLine_ReturnsNullAndKeepsLog()
    {
        var stdout = """{"type":"assistant","message":{"content":[{"type":"text","text":"Working..."}]}}""";

        var (resultJson, conversationLog) = AgentOutputParser.ParseStreamOutput(stdout, Logger);

        Assert.Null(resultJson);
        Assert.Contains("Working...", conversationLog);
    }

    [Fact]
    public void ParseStreamOutput_MultipleResults_PrefersOneWithStructuredOutput()
    {
        var stdout = string.Join("\n",
            """{"type":"result","subtype":"success","structured_output":{"outcome":"COMPLETE","detail":"All good"}}""",
            """{"type":"result","subtype":"success","result":"Follow-up text with no structured output"}""");

        var (resultJson, _) = AgentOutputParser.ParseStreamOutput(stdout, Logger);

        Assert.NotNull(resultJson);
        Assert.Contains("structured_output", resultJson);
        Assert.Contains("COMPLETE", resultJson);
    }
}
