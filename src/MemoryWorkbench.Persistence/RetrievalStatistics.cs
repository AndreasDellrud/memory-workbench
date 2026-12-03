using System.Security.Cryptography;
using System.Text;
using Marten;
using Npgsql;

namespace MemoryWorkbench.Persistence;

public sealed record RetrievalStatistics(
    string Id,
    string? Scope,
    long RetrievalCount,
    long HitCount,
    long AbstentionCount,
    DateTimeOffset LastRetrievedAtUtc)
{
    private const string MemoryPrefix = "memory:";
    internal static string MemoryKey(string memoryId) => MemoryPrefix + memoryId;
    internal string GetMemoryId() => Id[MemoryPrefix.Length..];
}

public sealed class RetrievalStatisticsWriter(IDocumentStore store, NpgsqlDataSource dataSource)
{
    public async Task RecordAsync(
        string scope, bool abstained, string[] memoryIds, DateTimeOffset retrievedAtUtc, CancellationToken cancellationToken)
    {
        await store.Storage.Database.EnsureStorageExistsAsync(typeof(RetrievalStatistics), cancellationToken);
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        using var identifiers = new NpgsqlCommandBuilder();
        var schema = identifiers.QuoteIdentifier(store.Options.DatabaseSchemaName);
        var scopeId = "scope:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(scope)));
        var ids = memoryIds.Select(RetrievalStatistics.MemoryKey).Prepend(scopeId).ToArray();

        await using var command = connection.CreateCommand();
        // One atomic increment for the scope and each returned memory, ordered consistently across writers.
        command.CommandText = $"""
            insert into {schema}.mt_doc_retrievalstatistics as stats (id, data)
            select id, jsonb_build_object(
                'Id', id,
                'Scope', case when id = @scope_id then @scope end,
                'RetrievalCount', 1,
                'HitCount', case when id = @scope_id and not @abstained then 1 else 0 end,
                'AbstentionCount', case when id = @scope_id and @abstained then 1 else 0 end,
                'LastRetrievedAtUtc', @retrieved_at)
            from (select distinct unnest(@ids) as id) as keys
            order by id
            on conflict (id) do update set data = stats.data || jsonb_build_object(
                'RetrievalCount', (stats.data ->> 'RetrievalCount')::bigint + 1,
                'HitCount', (stats.data ->> 'HitCount')::bigint + (excluded.data ->> 'HitCount')::bigint,
                'AbstentionCount', (stats.data ->> 'AbstentionCount')::bigint + (excluded.data ->> 'AbstentionCount')::bigint,
                'LastRetrievedAtUtc', greatest((stats.data ->> 'LastRetrievedAtUtc')::timestamptz, @retrieved_at))
            """;
        command.Parameters.AddWithValue("scope_id", scopeId);
        command.Parameters.AddWithValue("scope", scope);
        command.Parameters.AddWithValue("abstained", abstained);
        command.Parameters.AddWithValue("retrieved_at", retrievedAtUtc);
        command.Parameters.AddWithValue("ids", ids);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
