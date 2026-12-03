using Marten;
using MemoryWorkbench.Core;
using Npgsql;

namespace MemoryWorkbench.Persistence;

public sealed record DailyRetrievalStatistics(
    DateOnly Date, long RetrievalCount, long HitCount, long AbstentionCount, long RestCount, long McpCount);

public sealed record ScopeActivity(
    string Scope, MemoryScopeKind ScopeKind, long ActiveCount, long TotalCount,
    long RetrievalCount, long HitCount, long AbstentionCount, long RestCount, long McpCount,
    DateTimeOffset? LastRetrievedAtUtc);

public sealed record HotMemory(
    string Id, string Scope, AgentMemoryKind Kind, string TextSnippet, long RetrievalCount, DateTimeOffset LastRetrievedAtUtc);

public sealed record ColdMemory(
    string Id, string Scope, AgentMemoryKind Kind, string TextSnippet, DateTimeOffset SubmittedAtUtc);

public sealed record MemoryStatistics(
    long TotalRetrievals, long HitCount, long AbstentionCount, double HitRate, long RestCount, long McpCount,
    long ActiveMemoryCount, long SupersededMemoryCount, long RetiredMemoryCount, long PendingMemoryCount,
    long NeverRetrievedActiveCount, IReadOnlyList<DailyRetrievalStatistics> Daily, IReadOnlyList<ScopeActivity> Scopes,
    IReadOnlyList<HotMemory> HotMemories, IReadOnlyList<ColdMemory> ColdMemories);

public sealed partial class MemoryInspection
{
    public async Task<MemoryStatistics> GetStatisticsAsync(int days, CancellationToken cancellationToken)
    {
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var dates = Enumerable.Range(0, days).Select(index => today.AddDays(index - days + 1)).ToArray();
        var keys = dates.Select(RetrievalStatistics.DailyKey).ToArray();

        var summaries = await GetScopesAsync(cancellationToken);
        await using var session = store.QuerySession();
        var buckets = (await session.LoadManyAsync<RetrievalStatistics>(cancellationToken, keys))
            .ToDictionary(bucket => bucket.Id, StringComparer.Ordinal);
        var daily = dates.Select((date, index) =>
        {
            var bucket = buckets.GetValueOrDefault(keys[index]);
            return new DailyRetrievalStatistics(date, bucket?.RetrievalCount ?? 0, bucket?.HitCount ?? 0,
                bucket?.AbstentionCount ?? 0, bucket?.RestCount ?? 0, bucket?.McpCount ?? 0);
        }).ToArray();

        // Excluded also covers other dispositions. The audit transition identifies explicit retirements.
        var retired = await session.Query<MemoryHistoryEntry>()
            .LongCountAsync(entry => entry.Transition == "Retired", cancellationToken);
        var (hot, cold, coldCount) = await GetMemoryRankingsAsync(cancellationToken);
        var scopes = summaries.Select(scope => new ScopeActivity(scope.Project, scope.ScopeKind,
                scope.ActiveCount, scope.TotalCount, scope.RetrievalCount, scope.HitCount, scope.AbstentionCount,
                scope.RestCount, scope.McpCount, scope.LastRetrievedAtUtc))
            .OrderByDescending(scope => scope.RetrievalCount)
            .ThenByDescending(scope => scope.ActiveCount)
            .ThenBy(scope => scope.Scope, StringComparer.Ordinal)
            .ToArray();

        var total = scopes.Sum(scope => scope.RetrievalCount);
        var hits = scopes.Sum(scope => scope.HitCount);
        return new MemoryStatistics(total, hits, scopes.Sum(scope => scope.AbstentionCount),
            total == 0 ? 0 : (double)hits / total,
            scopes.Sum(scope => scope.RestCount), scopes.Sum(scope => scope.McpCount),
            scopes.Sum(scope => scope.ActiveCount), summaries.Sum(scope => scope.SupersededCount),
            retired, summaries.Sum(scope => scope.PendingCount), coldCount, daily, scopes, hot, cold);
    }

    private async Task<(List<HotMemory> Hot, List<ColdMemory> Cold, long ColdCount)> GetMemoryRankingsAsync(
        CancellationToken cancellationToken)
    {
        using var identifiers = new NpgsqlCommandBuilder();
        var schema = identifiers.QuoteIdentifier(store.Options.DatabaseSchemaName);
        // Keep the join, counts, ranking, and snippet truncation in PostgreSQL.
        await using var command = dataSource.CreateCommand($"""
            with active as (
                select memory.id, memory.data,
                    coalesce((stats.data ->> 'RetrievalCount')::bigint, 0) as reads,
                    (stats.data ->> 'LastRetrievedAtUtc')::timestamptz as last_read,
                    (memory.data ->> 'SubmittedAtUtc')::timestamptz as submitted
                from {schema}.mt_doc_agentmemoryrecord as memory
                left join {schema}.mt_doc_retrievalstatistics as stats on stats.id = @prefix || memory.id
                where memory.data ->> 'Lifecycle' = @active
            ), ranked as (
                (select *, 0::bigint as cold_count from active where reads > 0
                    order by reads desc, last_read desc, id limit 10)
                union all
                (select *, count(*) over () as cold_count from active where reads = 0
                    order by submitted desc, id limit 15)
            )
            select id, data ->> 'Project', (data ->> 'Kind')::int,
                case when length(data ->> 'Text') > 180 then left(data ->> 'Text', 179) || '…'
                    else data ->> 'Text' end,
                reads, last_read, submitted, cold_count
            from ranked
            order by reads desc, last_read desc, submitted desc, id
            """);
        command.Parameters.AddWithValue("prefix", RetrievalStatistics.MemoryPrefix);
        command.Parameters.AddWithValue("active", ((int)MemoryLifecycle.Active).ToString(System.Globalization.CultureInfo.InvariantCulture));

        var hot = new List<HotMemory>();
        var cold = new List<ColdMemory>();
        long coldCount = 0;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var id = reader.GetString(0);
            var scope = reader.GetString(1);
            var kind = (AgentMemoryKind)reader.GetInt32(2);
            var snippet = reader.GetString(3);
            var reads = reader.GetInt64(4);
            if (reads > 0)
                hot.Add(new HotMemory(id, scope, kind, snippet, reads, reader.GetFieldValue<DateTimeOffset>(5)));
            else
            {
                cold.Add(new ColdMemory(id, scope, kind, snippet, reader.GetFieldValue<DateTimeOffset>(6)));
                coldCount = reader.GetInt64(7);
            }
        }

        return (hot, cold, coldCount);
    }
}
