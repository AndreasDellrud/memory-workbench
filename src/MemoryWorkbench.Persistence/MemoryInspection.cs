using Marten;
using Marten.Linq.MatchesSql;
using MemoryWorkbench.Core;
using Npgsql;

namespace MemoryWorkbench.Persistence;

public sealed record MemoryScopeSummary(
    string Project,
    MemoryScopeKind ScopeKind,
    long TotalCount,
    long ActiveCount,
    long NonCurrentCount,
    long StaleCount,
    long DisputedCount,
    long SupersededCount,
    long DuplicateCount,
    long PendingCount,
    long ExcludedCount,
    DateTimeOffset? LatestSubmittedAtUtc,
    long RetrievalCount = 0,
    long HitCount = 0,
    long AbstentionCount = 0,
    DateTimeOffset? LastRetrievedAtUtc = null,
    long RestCount = 0,
    long McpCount = 0);

public sealed record MemoryInspectionQuery(
    string? Project,
    MemoryScopeKind? ScopeKind,
    MemoryLifecycle? Lifecycle,
    AgentMemoryKind? Kind,
    MemoryVerification? Verification,
    string? Search,
    bool OldestFirst,
    int Limit,
    int Offset)
{
    public string[] Tags { get; init; } = [];

    public const int DefaultLimit = 25;
    public const int MaximumLimit = 100;
    public const int MaximumOffset = 100_000;
    public const int MaximumSearchLength = 256;
}

public sealed record MemoryInspectionPage(
    IReadOnlyList<AgentMemoryRecord> Items, long TotalCount, int Limit, int Offset);

public sealed partial class MemoryInspection(IDocumentStore store, NpgsqlDataSource dataSource)
{
    // Classify stored keys, including documents written before ScopeKind was serialized.
    // Submission keys are canonical. Malformed reserved keys classify as Project.
    private const string OwnerScopeSql = """
        ((d.data ->> 'Project') = ?
            or ((d.data ->> 'Project') ~ ? and (d.data ->> 'Project') not in (?, ?)))
        """;

    public async Task<MemoryScopeSummary[]> GetScopesAsync(CancellationToken cancellationToken) =>
        (await GetScopeDataAsync(cancellationToken)).Summaries;

    private async Task<(MemoryScopeSummary[] Summaries, Dictionary<string, RetrievalStatistics> Reads)> GetScopeDataAsync(
        CancellationToken cancellationToken)
    {
        await using var session = store.QuerySession();
        var rows = await session.Query<AgentMemoryRecord>()
            .GroupBy(memory => new { memory.Project, memory.Lifecycle })
            .Select(group => new
            {
                group.Key.Project,
                group.Key.Lifecycle,
                Count = group.LongCount(),
                Latest = group.Max(memory => memory.SubmittedAtUtc)
            })
            .ToListAsync(cancellationToken);

        var reads = (await session.Query<RetrievalStatistics>()
            .Where(stats => stats.Scope != null)
            .ToListAsync(cancellationToken))
            .ToDictionary(stats => stats.Scope!, StringComparer.Ordinal);
        var lifecycleByScope = rows.ToLookup(row => row.Project, StringComparer.Ordinal);

        var summaries = lifecycleByScope.Select(group => group.Key).Union(reads.Keys, StringComparer.Ordinal).Select(scope =>
        {
            var group = lifecycleByScope[scope];
            var counts = group.ToDictionary(row => row.Lifecycle, row => row.Count);
            var total = group.Sum(row => row.Count);
            var active = counts.GetValueOrDefault(MemoryLifecycle.Active);
            var stats = reads.GetValueOrDefault(scope);
            return new MemoryScopeSummary(scope, MemoryScope.Classify(scope), total, active,
                total - active, counts.GetValueOrDefault(MemoryLifecycle.Stale),
                counts.GetValueOrDefault(MemoryLifecycle.Disputed), counts.GetValueOrDefault(MemoryLifecycle.Superseded),
                counts.GetValueOrDefault(MemoryLifecycle.Duplicate), counts.GetValueOrDefault(MemoryLifecycle.Pending),
                counts.GetValueOrDefault(MemoryLifecycle.Excluded), group.Max(row => (DateTimeOffset?)row.Latest),
                stats?.RetrievalCount ?? 0, stats?.HitCount ?? 0, stats?.AbstentionCount ?? 0, stats?.LastRetrievedAtUtc,
                stats?.RestCount ?? 0, stats?.McpCount ?? 0);
        }).OrderByDescending(scope => scope.LatestSubmittedAtUtc)
            .ThenBy(scope => scope.Project, StringComparer.Ordinal)
            .ToArray();
        return (summaries, reads);
    }

    public async Task<IReadOnlyDictionary<string, RetrievalStatistics>> GetMemoryStatisticsAsync(
        IEnumerable<string> memoryIds, CancellationToken cancellationToken)
    {
        var keys = memoryIds.Select(RetrievalStatistics.MemoryKey).ToArray();
        if (keys.Length == 0)
            return new Dictionary<string, RetrievalStatistics>();

        await using var session = store.QuerySession();
        var rows = await session.LoadManyAsync<RetrievalStatistics>(cancellationToken, keys);
        return rows.ToDictionary(stats => stats.GetMemoryId(), StringComparer.Ordinal);
    }

    public async Task<MemoryInspectionPage> SearchAsync(MemoryInspectionQuery filter, CancellationToken cancellationToken)
    {
        await using var session = store.QuerySession();
        IQueryable<AgentMemoryRecord> query = session.Query<AgentMemoryRecord>();
        if (filter.Project is { } project)
            query = query.Where(memory => memory.Project == project);

        if (filter.ScopeKind is { } scopeKind)
        {
            var ownerPattern = $"^{MemoryScope.OwnerPrefix}[A-Za-z0-9._-]{{1,{MemoryScope.MaximumOwnerIdLength}}}$";
            var predicate = scopeKind == MemoryScopeKind.Owner ? OwnerScopeSql : "not " + OwnerScopeSql;
            query = query.Where(memory => memory.MatchesSql(predicate, MemoryScope.PersonalScopeKey,
                ownerPattern, MemoryScope.OwnerPrefix + ".", MemoryScope.OwnerPrefix + ".."));
        }

        if (filter.Lifecycle is { } lifecycle)
            query = query.Where(memory => memory.Lifecycle == lifecycle);
        if (filter.Kind is { } kind)
            query = query.Where(memory => memory.Kind == kind);
        if (filter.Verification is { } verification)
            query = query.Where(memory => memory.Verification == verification);

        if (filter.Search is { } search)
        {
            // strpos treats '%' and '_' literally and keeps each searchable field independent.
            query = query.Where(memory => memory.MatchesSql("""
                exists (select 1 from (values (d.data ->> 'Text'), (d.data ->> 'Project'),
                    (d.data ->> 'SubmittedBy'), (d.data #>> '{Evidence,SourceId}'),
                    (d.data #>> '{Evidence,Locator}'), (d.data ->> 'Uncertainty')) as fields(value)
                    where strpos(lower(fields.value), lower(?)) > 0)
                """, search));
        }

        foreach (var tag in filter.Tags)
        {
            // JSON containment treats documents with absent, null, or empty tags as non-matches.
            var encoded = System.Text.Json.JsonSerializer.Serialize(new[] { tag });
            query = query.Where(memory => memory.MatchesSql("(d.data -> 'Tags') @> cast(? as jsonb)", encoded));
        }

        var total = await query.LongCountAsync(cancellationToken);
        var ordered = filter.OldestFirst
            ? query.OrderBy(memory => memory.SubmittedAtUtc).ThenBy(memory => memory.Id)
            : query.OrderByDescending(memory => memory.SubmittedAtUtc).ThenByDescending(memory => memory.Id);
        var items = await ordered.Skip(filter.Offset).Take(filter.Limit).ToListAsync(cancellationToken);
        return new MemoryInspectionPage(items, total, filter.Limit, filter.Offset);
    }
}
