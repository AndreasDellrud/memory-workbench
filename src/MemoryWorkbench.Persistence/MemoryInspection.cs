using Marten;
using Marten.Linq.MatchesSql;
using MemoryWorkbench.Core;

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
    DateTimeOffset LatestSubmittedAtUtc);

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
    public const int DefaultLimit = 25;
    public const int MaximumLimit = 100;
    public const int MaximumOffset = 100_000;
    public const int MaximumSearchLength = 256;
}

public sealed record MemoryInspectionPage(
    IReadOnlyList<AgentMemoryRecord> Items, long TotalCount, int Limit, int Offset);

public sealed class MemoryInspection(IDocumentStore store)
{
    // Classify stored keys, including documents written before ScopeKind was serialized.
    // Submission keys are canonical. Malformed reserved keys classify as Project.
    private const string OwnerScopeSql = """
        ((d.data ->> 'Project') = ?
            or ((d.data ->> 'Project') ~ ? and (d.data ->> 'Project') not in (?, ?)))
        """;

    public async Task<MemoryScopeSummary[]> GetScopesAsync(CancellationToken cancellationToken)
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

        return rows.GroupBy(row => row.Project, StringComparer.Ordinal).Select(group =>
        {
            var counts = group.ToDictionary(row => row.Lifecycle, row => row.Count);
            var total = group.Sum(row => row.Count);
            var active = counts.GetValueOrDefault(MemoryLifecycle.Active);
            return new MemoryScopeSummary(group.Key, MemoryScope.Classify(group.Key), total, active,
                total - active, counts.GetValueOrDefault(MemoryLifecycle.Stale),
                counts.GetValueOrDefault(MemoryLifecycle.Disputed), counts.GetValueOrDefault(MemoryLifecycle.Superseded),
                counts.GetValueOrDefault(MemoryLifecycle.Duplicate), counts.GetValueOrDefault(MemoryLifecycle.Pending),
                counts.GetValueOrDefault(MemoryLifecycle.Excluded), group.Max(row => row.Latest));
        }).OrderByDescending(scope => scope.LatestSubmittedAtUtc)
            .ThenBy(scope => scope.Project, StringComparer.Ordinal)
            .ToArray();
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

        var total = await query.LongCountAsync(cancellationToken);
        var ordered = filter.OldestFirst
            ? query.OrderBy(memory => memory.SubmittedAtUtc).ThenBy(memory => memory.Id)
            : query.OrderByDescending(memory => memory.SubmittedAtUtc).ThenByDescending(memory => memory.Id);
        var items = await ordered.Skip(filter.Offset).Take(filter.Limit).ToListAsync(cancellationToken);
        return new MemoryInspectionPage(items, total, filter.Limit, filter.Offset);
    }
}
