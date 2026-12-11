using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Marten;
using MemoryWorkbench.Core;
using Npgsql;

namespace MemoryWorkbench.Persistence;

public sealed record RetrievalStatistics(
    string Id,
    string? Scope,
    long RetrievalCount,
    long HitCount,
    long AbstentionCount,
    DateTimeOffset LastRetrievedAtUtc,
    long RestCount = 0,
    long McpCount = 0)
{
    public long FilteredCount { get; init; }
    public long UnfilteredCount { get; init; }
    public long TruncatedCount { get; init; }
    public long EmptyScopeAbstentionCount { get; init; }
    public long EmptyFilterAbstentionCount { get; init; }
    public long MemoryLimitAbstentionCount { get; init; }
    public Dictionary<string, long>? LatencyHistogram { get; init; }

    internal const string MemoryPrefix = "memory:";
    internal const string DailyPrefix = "daily:";
    internal static string DailyKey(DateOnly date) => DailyPrefix + date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    internal static string MemoryKey(string memoryId) => MemoryPrefix + memoryId;
    internal string GetMemoryId() => Id[MemoryPrefix.Length..];
}

public enum RetrievalChannel
{
    Rest,
    Mcp
}

public sealed record RetrievalMeasurement(
    TimeSpan Elapsed, bool Filtered, bool Truncated, RetrievalAbstention Abstention);

public enum RetrievalAbstention
{
    None,
    EmptyScope,
    EmptyFilter,
    MemoryLimit,
    CheckScope
}

public sealed class RetrievalStatisticsWriter(IDocumentStore store, NpgsqlDataSource dataSource)
{
    public async Task RecordAsync(
        string scope, bool abstained, string[] memoryIds, RetrievalChannel channel,
        DateTimeOffset retrievedAtUtc, CancellationToken cancellationToken, RetrievalMeasurement? measurement = null)
    {
        await store.Storage.Database.EnsureStorageExistsAsync(typeof(RetrievalStatistics), cancellationToken);
        var abstention = measurement?.Abstention;
        if (abstention == RetrievalAbstention.CheckScope)
        {
            await using var session = store.QuerySession();
            var hasScope = await session.Query<AgentMemoryRecord>().AnyAsync(memory => memory.Project == scope, cancellationToken)
                || await session.Query<KnowledgeCandidate>().AnyAsync(candidate => candidate.Project == scope, cancellationToken);
            abstention = hasScope ? RetrievalAbstention.EmptyFilter : RetrievalAbstention.EmptyScope;
        }

        // Millisecond upper bounds rounded to one significant digit keep each histogram bounded.
        var latencyBucket = measurement is null ? "0" : FormatLatencyBucket(measurement.Elapsed);
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        using var identifiers = new NpgsqlCommandBuilder();
        var schema = identifiers.QuoteIdentifier(store.Options.DatabaseSchemaName);
        var scopeId = "scope:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(scope)));
        retrievedAtUtc = retrievedAtUtc.ToUniversalTime();
        var dailyId = RetrievalStatistics.DailyKey(DateOnly.FromDateTime(retrievedAtUtc.UtcDateTime));
        var ids = memoryIds.Select(RetrievalStatistics.MemoryKey).Prepend(scopeId).Prepend(dailyId).ToArray();

        await using var command = connection.CreateCommand();
        // One atomic increment for the day, scope, and each returned memory, ordered consistently across writers.
        command.CommandText = $$"""
            insert into {{schema}}.mt_doc_retrievalstatistics as stats (id, data)
            select id, jsonb_build_object(
                'Id', id,
                'Scope', case when id = @scope_id then @scope end,
                'RetrievalCount', 1,
                'HitCount', case when id in (@scope_id, @daily_id) and not @abstained then 1 else 0 end,
                'AbstentionCount', case when id in (@scope_id, @daily_id) and @abstained then 1 else 0 end,
                'RestCount', case when id in (@scope_id, @daily_id) and @rest then 1 else 0 end,
                'McpCount', case when id in (@scope_id, @daily_id) and @mcp then 1 else 0 end,
                'LastRetrievedAtUtc', @retrieved_at)
                || case when @measured and id in (@scope_id, @daily_id) then jsonb_build_object(
                    'FilteredCount', @filtered,
                    'UnfilteredCount', @unfiltered,
                    'TruncatedCount', @truncated,
                    'EmptyScopeAbstentionCount', @empty_scope,
                    'EmptyFilterAbstentionCount', @empty_filter,
                    'MemoryLimitAbstentionCount', @memory_limit,
                    'LatencyHistogram', jsonb_build_object(@latency_bucket, 1))
                    else '{}'::jsonb end
            from (select distinct unnest(@ids) as id) as keys
            order by id
            on conflict (id) do update set data = stats.data || jsonb_build_object(
                'RetrievalCount', (stats.data ->> 'RetrievalCount')::bigint + 1,
                'HitCount', (stats.data ->> 'HitCount')::bigint + (excluded.data ->> 'HitCount')::bigint,
                'AbstentionCount', (stats.data ->> 'AbstentionCount')::bigint + (excluded.data ->> 'AbstentionCount')::bigint,
                'RestCount', coalesce((stats.data ->> 'RestCount')::bigint, 0) + (excluded.data ->> 'RestCount')::bigint,
                'McpCount', coalesce((stats.data ->> 'McpCount')::bigint, 0) + (excluded.data ->> 'McpCount')::bigint,
                'LastRetrievedAtUtc', greatest((stats.data ->> 'LastRetrievedAtUtc')::timestamptz, @retrieved_at))
                || case when @measured and excluded.id in (@scope_id, @daily_id) then jsonb_build_object(
                    'FilteredCount', coalesce((stats.data ->> 'FilteredCount')::bigint, 0) + @filtered,
                    'UnfilteredCount', coalesce((stats.data ->> 'UnfilteredCount')::bigint, 0) + @unfiltered,
                    'TruncatedCount', coalesce((stats.data ->> 'TruncatedCount')::bigint, 0) + @truncated,
                    'EmptyScopeAbstentionCount', coalesce((stats.data ->> 'EmptyScopeAbstentionCount')::bigint, 0) + @empty_scope,
                    'EmptyFilterAbstentionCount', coalesce((stats.data ->> 'EmptyFilterAbstentionCount')::bigint, 0) + @empty_filter,
                    'MemoryLimitAbstentionCount', coalesce((stats.data ->> 'MemoryLimitAbstentionCount')::bigint, 0) + @memory_limit,
                    'LatencyHistogram', coalesce(stats.data -> 'LatencyHistogram', '{}'::jsonb)
                        || jsonb_build_object(@latency_bucket,
                            coalesce((stats.data -> 'LatencyHistogram' ->> @latency_bucket)::bigint, 0) + 1))
                    else '{}'::jsonb end
            """;
        command.Parameters.AddWithValue("scope_id", scopeId);
        command.Parameters.AddWithValue("daily_id", dailyId);
        command.Parameters.AddWithValue("rest", channel == RetrievalChannel.Rest);
        command.Parameters.AddWithValue("mcp", channel == RetrievalChannel.Mcp);
        command.Parameters.AddWithValue("scope", scope);
        command.Parameters.AddWithValue("abstained", abstained);
        command.Parameters.AddWithValue("retrieved_at", retrievedAtUtc);
        command.Parameters.AddWithValue("ids", ids);
        command.Parameters.AddWithValue("measured", measurement is not null);
        command.Parameters.AddWithValue("filtered", measurement?.Filtered == true ? 1 : 0);
        command.Parameters.AddWithValue("unfiltered", measurement?.Filtered == false ? 1 : 0);
        command.Parameters.AddWithValue("truncated", measurement?.Truncated == true ? 1 : 0);
        command.Parameters.AddWithValue("empty_scope", abstention == RetrievalAbstention.EmptyScope ? 1 : 0);
        command.Parameters.AddWithValue("empty_filter", abstention == RetrievalAbstention.EmptyFilter ? 1 : 0);
        command.Parameters.AddWithValue("memory_limit", abstention == RetrievalAbstention.MemoryLimit ? 1 : 0);
        command.Parameters.AddWithValue("latency_bucket", latencyBucket);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static string FormatLatencyBucket(TimeSpan elapsed)
    {
        var milliseconds = Math.Max(1L, (long)Math.Ceiling(elapsed.TotalMilliseconds));
        long width = 1;
        while (milliseconds > width * 10)
            width *= 10;
        return ((milliseconds + width - 1) / width * width).ToString(CultureInfo.InvariantCulture);
    }
}
