using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;
using Npgsql;
using TaskBoard.Worker.Models;

namespace TaskBoard.Worker.Clients;

/// <summary>
/// <see cref="ICrossReferenceResolver"/> for the DB board. Text refs: <c>#N</c>. Structured refs from
/// <c>board_card.parent_card_id</c>: children → <c>sub_item</c>, parent → <c>parent_item</c>
/// (same reference types as <see cref="GitHubCrossReferenceResolver"/>).
/// </summary>
public sealed partial class DbCrossReferenceResolver(
    NpgsqlDataSource dataSource,
    IOptions<DbBoardOptions> options) : ICrossReferenceResolver
{
    private readonly string _project = options.Value.Project;

    [GeneratedRegex(@"(?<![\w&])#(\d+)\b")]
    private static partial Regex CardReferencePattern();

    public Task<IReadOnlyList<CardReference>> ParseTextReferencesAsync(string text, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(text))
            return Task.FromResult<IReadOnlyList<CardReference>>([]);

        var seen = new HashSet<string>();
        var refs = new List<CardReference>();
        foreach (Match m in CardReferencePattern().Matches(text))
        {
            var id = m.Groups[1].Value;
            if (seen.Add(id))
                refs.Add(new CardReference(id, "mention", $"#{id}", null));
        }
        return Task.FromResult<IReadOnlyList<CardReference>>(refs);
    }

    public async Task<IReadOnlyList<CardReference>> GetStructuredReferencesAsync(string cardId, CancellationToken cancellationToken)
    {
        await using var cmd = dataSource.CreateCommand(
            """
            SELECT c.card_id, c.title, 'sub_item' FROM board_card c
            WHERE c.parent_card_id = $1 AND c.project_id = $2
            UNION ALL
            SELECT p.card_id, p.title, 'parent_item' FROM board_card c JOIN board_card p ON p.card_id = c.parent_card_id
            WHERE c.card_id = $1 AND c.project_id = $2 AND p.project_id = $2
            ORDER BY 3, 1
            """);
        cmd.Parameters.AddWithValue(DbTaskBoardClient.ParseId(cardId));
        cmd.Parameters.AddWithValue(_project);
        await using var r = await cmd.ExecuteReaderAsync(cancellationToken);
        var refs = new List<CardReference>();
        while (await r.ReadAsync(cancellationToken))
            refs.Add(new CardReference(r.GetInt64(0).ToString(), r.GetString(2), null, r.GetString(1)));
        return refs;
    }
}
