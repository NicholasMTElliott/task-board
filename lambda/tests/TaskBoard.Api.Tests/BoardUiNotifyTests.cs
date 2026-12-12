using System.Text;

namespace TaskBoard.Api.Tests;

/// <summary>
/// UX3 slice 1 (V39): every change the board shows notifies <c>aiboard_ui</c> with "{project} {card} {L|D}", never
/// content; lease renewals and no-op updates stay silent; V32's worker channel is untouched.
/// </summary>
// One collection with the quota tests: a quota change notifies every project ("{project} 0 Q"), which would show up in a
// test that counts the notifications of its own project.
[Collection("UiNotify")]
public class BoardUiNotifyTests
{
    private static async Task WithDbAsync(Func<LiveDb, Task> body)
    {
        var f = await LiveDb.TryCreateAsync();
        if (f is null) return;
        await using (f) await body(f);
    }

    [Fact]
    public Task CardInsertUpdateDelete_NotifyList() => WithDbAsync(async f =>
    {
        long card = 0;
        var inserted = await f.CollectAsync(async () => card = await f.NewCardAsync("Backlog"));
        Assert.Equal([$"{f.Project} {card} L"], inserted);
        Assert.Equal([$"{f.Project} {card} L"], await f.CollectAsync(() => f.ExecAsync("UPDATE board_card SET column_name = 'Designed' WHERE card_id = $1", card)));
        Assert.Equal([$"{f.Project} {card} L"], await f.CollectAsync(() => f.ExecAsync("DELETE FROM board_card WHERE card_id = $1", card)));
    });

    [Fact]
    public Task EachShownCardColumn_NotifiesList() => WithDbAsync(async f =>
    {
        var card = await f.NewCardAsync("Backlog");
        foreach (var set in new[]
        {
            "title = 'x'", "body = 'x'", "fields = '{\"a\":\"b\"}'", "labels = '{x}'", "assignees = '{x}'", "priority = 'P1'",
            "card_type = 'task'", "estimate = 3", "is_closed = TRUE", "approval_mode = 'every_step'", "contract_status = 'approved'",
        })
            Assert.Equal([$"{f.Project} {card} L"], await f.CollectAsync(() => f.ExecAsync($"UPDATE board_card SET {set} WHERE card_id = $1", card)));
        var parent = await f.NewCardAsync("Backlog");
        // V40: the new parent's page lists this child, so it is told too.
        Assert.Equal([$"{f.Project} {card} L", $"{f.Project} {parent} L"], await f.CollectAsync(() => f.ExecAsync("UPDATE board_card SET parent_card_id = $2 WHERE card_id = $1", card, parent)));
    });

    [Fact]
    public Task ChildCard_NotifiesItsParents() => WithDbAsync(async f =>
    {
        var parent = await f.NewCardAsync("Backlog");
        var other = await f.NewCardAsync("Backlog");
        long child = 0;
        var inserted = await f.CollectAsync(async () =>
            child = (long)(await f.ScalarAsync("INSERT INTO board_card (project_id, title, column_name, parent_card_id) VALUES ($1, 't', 'Backlog', $2) RETURNING card_id", f.Project, parent))!);
        Assert.Equal([$"{f.Project} {child} L", $"{f.Project} {parent} L"], inserted);
        // Re-parenting tells the old and the new parent.
        Assert.Equal([$"{f.Project} {child} L", $"{f.Project} {parent} L", $"{f.Project} {other} L"],
            await f.CollectAsync(() => f.ExecAsync("UPDATE board_card SET parent_card_id = $2 WHERE card_id = $1", child, other)));
        Assert.Equal([$"{f.Project} {child} L", $"{f.Project} {other} L"], await f.CollectAsync(() => f.ExecAsync("DELETE FROM board_card WHERE card_id = $1", child)));
    });

    [Fact]
    public Task NoOpUpdate_IsSilent_OnEveryChildTable() => WithDbAsync(async f =>
    {
        var card = await f.NewCardAsync("Backlog");
        await f.ExecAsync("INSERT INTO card_question (card_id, batch_id, seq, asked_in, question) VALUES ($1, gen_random_uuid(), 1, 'x', 'Which?')", card);
        var step = (long)(await f.ScalarAsync("INSERT INTO task_step (card_id, seq, label, title) VALUES ($1, 1, '1', 'One') RETURNING step_id", card))!;
        await f.ExecAsync("INSERT INTO step_attempt (step_id, n) VALUES ($1, 1)", step);
        await f.ExecAsync("INSERT INTO card_section (card_id, section_key, content, content_hash, position, updated_by, updated_kind) VALUES ($1, 'design', 'v1', '', 0, 'a', 'agent')", card);
        await f.ExecAsync("INSERT INTO board_comment (card_id, author, body) VALUES ($1, 'me', 'hi')", card);
        await f.ExecAsync("INSERT INTO card_event (card_id, kind, author, body) VALUES ($1, 'run', 'agent', 'b')", card);
        Assert.Empty(await f.CollectAsync(async () =>
        {
            await f.ExecAsync("UPDATE card_question SET question = question WHERE card_id = $1", card);
            await f.ExecAsync("UPDATE task_step SET title = title WHERE step_id = $1", step);
            await f.ExecAsync("UPDATE step_attempt SET n = n WHERE step_id = $1", step);
            await f.ExecAsync("UPDATE card_section SET content = content WHERE card_id = $1", card);
            await f.ExecAsync("UPDATE board_comment SET body = body WHERE card_id = $1", card);
            await f.ExecAsync("UPDATE card_event SET body = body WHERE card_id = $1", card);
        }));
    });

    [Fact]
    public Task ChildTables_NotifyTheirKind() => WithDbAsync(async f =>
    {
        var card = await f.NewCardAsync("Backlog");
        var l = $"{f.Project} {card} L";
        var d = $"{f.Project} {card} D";

        Assert.Equal([l], await f.CollectAsync(() => f.ExecAsync(
            "INSERT INTO card_question (card_id, batch_id, seq, asked_in, question) VALUES ($1, gen_random_uuid(), 1, 'x', 'Which?')", card)));
        Assert.Equal([l], await f.CollectAsync(() => f.ExecAsync("UPDATE card_question SET status = 'answered' WHERE card_id = $1", card)));

        long step = 0, attempt = 0;
        Assert.Equal([l], await f.CollectAsync(async () =>
            step = (long)(await f.ScalarAsync("INSERT INTO task_step (card_id, seq, label, title) VALUES ($1, 1, '1', 'One') RETURNING step_id", card))!));
        Assert.Equal([l], await f.CollectAsync(async () =>
            attempt = (long)(await f.ScalarAsync("INSERT INTO step_attempt (step_id, n) VALUES ($1, 1) RETURNING attempt_id", step))!));
        Assert.Equal([l], await f.CollectAsync(() => f.ExecAsync("UPDATE step_attempt SET status = 'presented' WHERE attempt_id = $1", attempt)));
        Assert.Equal([d], await f.CollectAsync(() => f.ExecAsync(
            "INSERT INTO step_evidence (attempt_id, seq, kind, caption, artifact_sha256, content_type, bytes) VALUES ($1, 1, 'log', 'c', 'abc', 'text/plain', 1)", attempt)));
        Assert.Equal([l], await f.CollectAsync(() => f.ExecAsync("UPDATE task_step SET title = 'Two' WHERE step_id = $1", step)));

        Assert.Equal([d], await f.CollectAsync(() => f.ExecAsync(
            "INSERT INTO card_section (card_id, section_key, content, content_hash, position, updated_by, updated_kind) VALUES ($1, 'design', 'v1', '', 0, 'a', 'agent')", card)));
        Assert.Equal([d], await f.CollectAsync(() => f.ExecAsync("UPDATE card_section SET content = 'v2' WHERE card_id = $1", card)));
        Assert.Equal([d], await f.CollectAsync(() => f.ExecAsync("DELETE FROM card_section WHERE card_id = $1", card)));
        Assert.Equal([d], await f.CollectAsync(() => f.ExecAsync("INSERT INTO board_comment (card_id, author, body) VALUES ($1, 'me', 'hi')", card)));
        Assert.Equal([d], await f.CollectAsync(() => f.ExecAsync("INSERT INTO card_event (card_id, kind, author, body) VALUES ($1, 'run', 'agent', 'b')", card)));

        Assert.Equal([l], await f.CollectAsync(() => f.ExecAsync("DELETE FROM task_step WHERE step_id = $1", step))); // cascade: attempt, evidence
    });

    [Fact]
    public Task Dependency_NotifiesBothCards() => WithDbAsync(async f =>
    {
        var blocked = await f.NewCardAsync("Backlog");
        var blocker = await f.NewCardAsync("Backlog");
        var both = new[] { $"{f.Project} {blocked} L", $"{f.Project} {blocker} L" }.Order().ToArray();
        Assert.Equal(both, (await f.CollectAsync(() => f.ExecAsync("INSERT INTO board_card_dependency (blocked_card_id, blocker_card_id) VALUES ($1, $2)", blocked, blocker))).Order().ToArray());
        Assert.Equal(both, (await f.CollectAsync(() => f.ExecAsync("DELETE FROM board_card_dependency WHERE blocked_card_id = $1", blocked))).Order().ToArray());
    });

    [Fact]
    public Task LeaseRenewal_IsSilent_ThenARealChangeIsFirst() => WithDbAsync(async f =>
    {
        var card = await f.NewCardAsync("Ready for Design");
        await f.ExecAsync("UPDATE board_card SET claim_token = 't', claim_expires_utc = NOW() + interval '2 minutes', claimed_by = 'w', claimed_at_utc = NOW(), claimed_column = column_name WHERE card_id = $1", card);
        var seen = await f.CollectAsync(async () =>
        {
            await f.ExecAsync("UPDATE board_card SET claim_expires_utc = NOW() + interval '2 minutes' WHERE card_id = $1", card);
            await f.ExecAsync("UPDATE board_card SET claim_expires_utc = NOW() + interval '3 minutes' WHERE card_id = $1", card);
        });
        Assert.Empty(seen);
        Assert.Equal([$"{f.Project} {card} L"], await f.CollectAsync(() => f.ExecAsync("UPDATE board_card SET column_name = 'Designed' WHERE card_id = $1", card)));
    });

    [Fact]
    public Task ClaimAndRelease_NotifyList() => WithDbAsync(async f =>
    {
        var card = await f.NewCardAsync("Ready for Design");
        var l = $"{f.Project} {card} L";
        Assert.Equal([l], await f.CollectAsync(() => f.ExecAsync(
            "UPDATE board_card SET claim_token = 't', claim_expires_utc = NOW() + interval '2 minutes', claimed_by = 'w', claimed_at_utc = NOW(), claimed_column = column_name WHERE card_id = $1", card)));
        Assert.Equal([l], await f.CollectAsync(() => f.ExecAsync(
            "UPDATE board_card SET claim_token = NULL, claim_expires_utc = NULL, claimed_by = NULL, claimed_at_utc = NULL, claimed_column = NULL WHERE card_id = $1", card)));
    });

    [Fact]
    public Task NoOpUpdate_IsSilent() => WithDbAsync(async f =>
    {
        var card = await f.NewCardAsync("Backlog");
        Assert.Empty(await f.CollectAsync(async () =>
        {
            await f.ExecAsync("UPDATE board_card SET title = title WHERE card_id = $1", card);
            await f.ExecAsync("UPDATE board_card SET column_name = column_name, fields = fields WHERE card_id = $1", card);
        }));
    });

    [Fact]
    public Task HugeSection_PayloadStaysSmall() => WithDbAsync(async f =>
    {
        var card = await f.NewCardAsync("Backlog");
        var seen = await f.CollectAsync(() => f.ExecAsync(
            "INSERT INTO card_section (card_id, section_key, content, content_hash, position, updated_by, updated_kind) VALUES ($1, 'design', $2, '', 0, 'a', 'agent')",
            card, new string('x', 100_000)));
        var payload = Assert.Single(seen);
        Assert.True(Encoding.UTF8.GetByteCount(payload) < 100, payload);
    });

    [Fact]
    public Task FiftyEventsInOneTransaction_OnePayload() => WithDbAsync(async f =>
    {
        var card = await f.NewCardAsync("Backlog");
        var seen = await f.CollectAsync(() => f.ExecAsync(
            "INSERT INTO card_event (card_id, kind, author, body) SELECT $1, 'run', 'agent', 'b' || g FROM generate_series(1, 50) g", card));
        Assert.Equal([$"{f.Project} {card} D"], seen);
    });

    [Fact]
    public Task RolledBackWrite_IsSilent() => WithDbAsync(async f =>
    {
        var card = await f.NewCardAsync("Backlog");
        Assert.Empty(await f.CollectAsync(async () =>
        {
            await using var conn = await f.Db.OpenConnectionAsync();
            await using var tx = await conn.BeginTransactionAsync();
            await using (var cmd = new Npgsql.NpgsqlCommand("UPDATE board_card SET column_name = 'Designed' WHERE card_id = $1", conn, tx))
            {
                cmd.Parameters.AddWithValue(card);
                await cmd.ExecuteNonQueryAsync();
            }
            await tx.RollbackAsync();
        }));
    });

    [Fact]
    public Task WorkerChannel_StillSendsTheBareProjectId() => WithDbAsync(async f =>
    {
        await using var worker = await NotifyListener.StartAsync(f.Project, "aiboard_board", bareProjectPayload: true);
        var card = await f.NewCardAsync("Backlog");
        Assert.Equal(f.Project, await worker.NextAsync(TimeSpan.FromSeconds(10)));
        await f.ExecAsync("UPDATE board_card SET column_name = 'Designed' WHERE card_id = $1", card);
        Assert.Equal(f.Project, await worker.NextAsync(TimeSpan.FromSeconds(10)));
    });
}
