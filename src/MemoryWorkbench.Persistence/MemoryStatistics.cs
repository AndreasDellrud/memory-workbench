using System.Globalization;
using Marten;
using MemoryWorkbench.Core;
using Npgsql;

namespace MemoryWorkbench.Persistence;

public sealed record DailyRetrievalStatistics(
    DateOnly Date, long RetrievalCount, long HitCount, long AbstentionCount, long RestCount, long McpCount)
{
    public RetrievalQuality RetrievalQuality { get; init; } = RetrievalQuality.Empty;
}

public sealed record ScopeActivity(
    string Scope, MemoryScopeKind ScopeKind, long ActiveCount, long TotalCount,
    long RetrievalCount, long HitCount, long AbstentionCount, long RestCount, long McpCount,
    DateTimeOffset? LastRetrievedAtUtc)
{
    public RetrievalQuality RetrievalQuality { get; init; } = RetrievalQuality.Empty;
}

public sealed record HotMemory(
    string Id, string Scope, AgentMemoryKind Kind, string TextSnippet, long RetrievalCount, DateTimeOffset LastRetrievedAtUtc);

public sealed record ColdMemory(
    string Id, string Scope, AgentMemoryKind Kind, string TextSnippet, DateTimeOffset SubmittedAtUtc);

public sealed record MemoryStatistics(
    long TotalRetrievals, long HitCount, long AbstentionCount, double HitRate, long RestCount, long McpCount,
    long ActiveMemoryCount, long SupersededMemoryCount, long RetiredMemoryCount, long PendingMemoryCount,
    long NeverRetrievedActiveCount, IReadOnlyList<DailyRetrievalStatistics> Daily, IReadOnlyList<ScopeActivity> Scopes,
    IReadOnlyList<HotMemory> HotMemories, IReadOnlyList<ColdMemory> ColdMemories)
{
    public RetrievalQuality RetrievalQuality { get; init; } = RetrievalQuality.Empty;
    public RetrievalQuality RecentRetrievalQuality { get; init; } = RetrievalQuality.Empty;
}

/// <summary>
/// Percentiles are approximate histogram upper bounds in milliseconds. Samples and truncation rate
/// cover instrumented successful context reads, including abstentions. Legacy counts remain available
/// on the containing statistics records.
/// </summary>
public sealed record RetrievalQuality(
    long SampleCount, long FilteredCount, long UnfilteredCount, long TruncatedCount, double TruncationRate,
    long EmptyScopeAbstentionCount, long EmptyFilterAbstentionCount, long MemoryLimitAbstentionCount,
    long? ApproximateLatencyP50Ms, long? ApproximateLatencyP95Ms)
{
    internal static RetrievalQuality Empty { get; } = new(0, 0, 0, 0, 0, 0, 0, 0, null, null);

    internal static RetrievalQuality Aggregate(IEnumerable<RetrievalStatistics> observations)
    {
        long filtered = 0, unfiltered = 0, truncated = 0, emptyScope = 0, emptyFilter = 0, memoryLimit = 0;
        var histogram = new SortedDictionary<long, long>();
        foreach (var observation in observations)
        {
            filtered += observation.FilteredCount;
            unfiltered += observation.UnfilteredCount;
            truncated += observation.TruncatedCount;
            emptyScope += observation.EmptyScopeAbstentionCount;
            emptyFilter += observation.EmptyFilterAbstentionCount;
            memoryLimit += observation.MemoryLimitAbstentionCount;

            if (observation.LatencyHistogram is null)
                continue;
            foreach (var (bucket, count) in observation.LatencyHistogram)
            {
                var upperBound = long.Parse(bucket, CultureInfo.InvariantCulture);
                histogram[upperBound] = histogram.GetValueOrDefault(upperBound) + count;
            }
        }

        var sampleCount = filtered + unfiltered;
        if (sampleCount == 0)
            return Empty;

        var latencyCount = histogram.Values.Sum();
        return new RetrievalQuality(sampleCount, filtered, unfiltered, truncated, (double)truncated / sampleCount,
            emptyScope, emptyFilter, memoryLimit, Percentile(0.5m), Percentile(0.95m));

        long? Percentile(decimal fraction)
        {
            var rank = (long)Math.Ceiling(latencyCount * fraction);
            long cumulative = 0;
            foreach (var (upperBound, count) in histogram)
            {
                cumulative += count;
                if (cumulative >= rank)
                    return upperBound;
            }

            return null;
        }
    }
}

public sealed partial class MemoryInspection
{
    public async Task<MemoryStatistics> GetStatisticsAsync(int days, CancellationToken cancellationToken)
    {
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var dates = Enumerable.Range(0, days).Select(index => today.AddDays(index - days + 1)).ToArray();
        var keys = dates.Select(RetrievalStatistics.DailyKey).ToArray();

        var (summaries, reads) = await GetScopeDataAsync(cancellationToken);
        await using var session = store.QuerySession();
        var buckets = (await session.LoadManyAsync<RetrievalStatistics>(cancellationToken, keys))
            .ToDictionary(bucket => bucket.Id, StringComparer.Ordinal);
        var daily = dates.Select((date, index) =>
        {
            var bucket = buckets.GetValueOrDefault(keys[index]);
            return new DailyRetrievalStatistics(date, bucket?.RetrievalCount ?? 0, bucket?.HitCount ?? 0,
                bucket?.AbstentionCount ?? 0, bucket?.RestCount ?? 0, bucket?.McpCount ?? 0)
            {
                RetrievalQuality = bucket is null ? RetrievalQuality.Empty : RetrievalQuality.Aggregate([bucket])
            };
        }).ToArray();

        // Excluded also covers other dispositions. The audit transition identifies explicit retirements.
        var retired = await session.Query<MemoryHistoryEntry>()
            .LongCountAsync(entry => entry.Transition == "Retired", cancellationToken);
        var (hot, cold, coldCount) = await GetMemoryRankingsAsync(cancellationToken);
        var scopes = summaries.Select(scope => new ScopeActivity(scope.Project, scope.ScopeKind,
                scope.ActiveCount, scope.TotalCount, scope.RetrievalCount, scope.HitCount, scope.AbstentionCount,
                scope.RestCount, scope.McpCount, scope.LastRetrievedAtUtc)
            {
                RetrievalQuality = reads.TryGetValue(scope.Project, out var observation)
                    ? RetrievalQuality.Aggregate([observation])
                    : RetrievalQuality.Empty
            })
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
            retired, summaries.Sum(scope => scope.PendingCount), coldCount, daily, scopes, hot, cold)
        {
            RetrievalQuality = RetrievalQuality.Aggregate(reads.Values),
            RecentRetrievalQuality = RetrievalQuality.Aggregate(buckets.Values)
        };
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
