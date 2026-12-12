using Marten;
using Npgsql;

namespace MemoryWorkbench.Persistence;

public sealed record DiscussionRevisionSubmission(
    string Project, string ThreadId, int ExpectedRevision, string SubmissionId,
    string Summary, string SourceId, string Locator, string SubmittedBy);

public sealed record DiscussionRevisionReceipt(string Project, string ThreadId, int Revision, string SubmissionId);

public sealed record DiscussionRecallItem(
    string ThreadId, int Revision, string Summary, string SourceId, string Locator,
    DateTimeOffset UpdatedAtUtc, string Reason);

public sealed record DiscussionRevision(
    string Id, string Project, string ThreadId, int Revision, string SubmissionId,
    string Summary, string SourceId, string Locator, string SubmittedBy, DateTimeOffset UpdatedAtUtc)
{
    internal bool Matches(DiscussionRevisionSubmission submission) =>
        Project == submission.Project && ThreadId == submission.ThreadId
        && Revision - 1 == submission.ExpectedRevision && SubmissionId == submission.SubmissionId
        && Summary == submission.Summary && SourceId == submission.SourceId
        && Locator == submission.Locator && SubmittedBy == submission.SubmittedBy;

    internal DiscussionRevisionReceipt Receipt => new(Project, ThreadId, Revision, SubmissionId);
}

public sealed record DiscussionThreadHead(string Id, string Project, string RevisionId);

public sealed class DiscussionRevisionAccessException()
    : Exception("The caller cannot access this discussion revision.");

public sealed class DiscussionRevisionConflictException()
    : Exception("The expected revision or submission ID conflicts with an accepted discussion revision.");

public sealed class DiscussionRepository(
    IDocumentStore store, NpgsqlDataSource dataSource, ILocalEmbeddingProvider? embeddingProvider = null)
{
    private const int SubmissionLockNamespace = 0x4D574201;
    private const int ThreadLockNamespace = 0x4D574202;
    private const string LexicalReason = "Matching terms in the current discussion summary.";
    private const string SemanticReason = "Similar wording or meaning in the current discussion summary.";
    private const int MaximumSemanticCandidates = 32;
    private const double MinimumSemanticSimilarity = 0.50;

    public async Task<DiscussionRevisionReceipt> SubmitAsync(
        DiscussionRevisionSubmission submission, IReadOnlyCollection<string> allowedSourceIds,
        CancellationToken cancellationToken)
    {
        if (!allowedSourceIds.Contains(submission.SourceId, StringComparer.Ordinal))
            throw new DiscussionRevisionAccessException();

        var threadKey = AcceptedWorkIdentity.Hash(new { submission.Project, submission.ThreadId });
        var submissionKey = AcceptedWorkIdentity.Hash(new { submission.Project, submission.SubmissionId });
        await using var session = store.LightweightSession();
        await session.BeginTransactionAsync(cancellationToken);
        // Every writer acquires the submission lock before the thread lock.
        await LockAsync(session, SubmissionLockNamespace, submissionKey, cancellationToken);
        await LockAsync(session, ThreadLockNamespace, threadKey, cancellationToken);

        var existing = await session.LoadAsync<DiscussionRevision>(submissionKey, cancellationToken);
        if (existing is not null)
        {
            RequireRevisionAccess(existing, submission.SubmittedBy, allowedSourceIds);
            return existing.Matches(submission) ? existing.Receipt : throw new DiscussionRevisionConflictException();
        }

        var head = await session.LoadAsync<DiscussionThreadHead>(threadKey, cancellationToken);
        var currentRevision = 0;
        if (head is not null)
        {
            var current = await session.LoadAsync<DiscussionRevision>(head.RevisionId, cancellationToken)
                ?? throw new InvalidOperationException("The discussion head references a missing revision.");
            RequireRevisionAccess(current, submission.SubmittedBy, allowedSourceIds);
            currentRevision = current.Revision;
        }
        if (currentRevision != submission.ExpectedRevision || currentRevision == int.MaxValue)
            throw new DiscussionRevisionConflictException();

        var revision = new DiscussionRevision(submissionKey, submission.Project, submission.ThreadId,
            currentRevision + 1, submission.SubmissionId, submission.Summary, submission.SourceId,
            submission.Locator, submission.SubmittedBy, DateTimeOffset.UtcNow);
        session.Insert(revision);
        session.Store(new DiscussionThreadHead(threadKey, submission.Project, revision.Id));
        await session.SaveChangesAsync(cancellationToken);
        return revision.Receipt;
    }

    public async Task<IReadOnlyList<DiscussionRecallItem>> RecallAsync(
        string project, string query, int limit, IReadOnlyCollection<string> allowedSourceIds,
        CancellationToken cancellationToken)
    {
        if (allowedSourceIds.Count == 0) return [];
        await store.Storage.Database.EnsureStorageExistsAsync(typeof(DiscussionRevision), cancellationToken);
        await store.Storage.Database.EnsureStorageExistsAsync(typeof(DiscussionThreadHead), cancellationToken);
        var candidates = await ReadRecallCandidatesAsync(project, query, limit, allowedSourceIds, cancellationToken);
        var lexical = LexicalMatches(candidates, limit);
        if (embeddingProvider is null || candidates.Count is 0 or > MaximumSemanticCandidates || lexical.Count == limit)
            return lexical;

        var semantic = await RankSemanticAsync(embeddingProvider, query, candidates, limit - lexical.Count, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();

        // The model can take long enough for a head to move. Confirm the snapshot before using its scores.
        var current = await ReadRecallCandidatesAsync(project, query, limit, allowedSourceIds, cancellationToken);
        if (!candidates.SequenceEqual(current))
            return LexicalMatches(current, limit);

        return lexical.Concat(semantic).ToArray();
    }

    private static async Task<IReadOnlyList<DiscussionRecallItem>> RankSemanticAsync(
        ILocalEmbeddingProvider provider, string query, IReadOnlyList<RecallCandidate> candidates, int limit,
        CancellationToken cancellationToken)
    {
        var texts = new List<string>(candidates.Count + 1) { query };
        texts.AddRange(candidates.Select(candidate => candidate.Item.Summary));
        var vectors = await provider.EncodeAsync(texts, cancellationToken);
        if (vectors is null || vectors.Length != texts.Count || vectors[0] is not { Length: > 0 } queryVector)
            return [];

        var semantic = new List<(DiscussionRecallItem Item, double Similarity)>();
        for (var index = 0; index < candidates.Count; index++)
        {
            var candidate = candidates[index];
            var similarity = CosineSimilarity(queryVector, vectors[index + 1]);
            if (!double.IsFinite(similarity))
                return [];

            if (!candidate.IsLexicalMatch && similarity >= MinimumSemanticSimilarity)
                semantic.Add((candidate.Item with { Reason = SemanticReason }, similarity));
        }

        return semantic.OrderByDescending(match => match.Similarity)
            .Take(limit)
            .Select(match => match.Item)
            .ToArray();
    }

    private async Task<List<RecallCandidate>> ReadRecallCandidatesAsync(
        string project, string query, int limit, IReadOnlyCollection<string> allowedSourceIds,
        CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        using var identifiers = new NpgsqlCommandBuilder();
        var schema = identifiers.QuoteIdentifier(store.Options.DatabaseSchemaName);
        command.CommandText = $$"""
            with authorized_revisions as materialized (
                select revision.data
                from {{schema}}.mt_doc_discussionthreadhead as head
                join {{schema}}.mt_doc_discussionrevision as revision on revision.id = head.data ->> 'RevisionId'
                where head.data ->> 'Project' collate "C" = @project
                    and revision.data ->> 'Project' collate "C" = @project
                    and revision.data ->> 'SourceId' collate "C" = any(@sources)
            ),
            search as (
                select data, to_tsvector('english', data ->> 'Summary') as terms,
                    plainto_tsquery('english', @query) as keywords
                from authorized_revisions
            )
            select data ->> 'ThreadId', (data ->> 'Revision')::int, data ->> 'Summary',
                data ->> 'SourceId', data ->> 'Locator', (data ->> 'UpdatedAtUtc')::timestamptz as updated_at,
                terms @@ keywords as lexical_match
            from search
            where @include_semantic or terms @@ keywords
            order by lexical_match desc, ts_rank_cd(terms, keywords) desc, updated_at desc,
                data ->> 'ThreadId' collate "C"
            limit @limit
            """;
        command.Parameters.AddWithValue("project", project);
        command.Parameters.AddWithValue("query", query);
        command.Parameters.AddWithValue("include_semantic", embeddingProvider is not null);
        command.Parameters.AddWithValue("limit", embeddingProvider is null ? limit : Math.Max(limit, MaximumSemanticCandidates + 1));
        command.Parameters.AddWithValue("sources", allowedSourceIds.ToArray());
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var items = new List<RecallCandidate>();
        while (await reader.ReadAsync(cancellationToken))
        {
            var item = new DiscussionRecallItem(reader.GetString(0), reader.GetInt32(1), reader.GetString(2),
                reader.GetString(3), reader.GetString(4), reader.GetFieldValue<DateTimeOffset>(5), LexicalReason);
            items.Add(new RecallCandidate(item, reader.GetBoolean(6)));
        }
        return items;
    }

    private static IReadOnlyList<DiscussionRecallItem> LexicalMatches(IEnumerable<RecallCandidate> candidates, int limit) =>
        candidates.Where(candidate => candidate.IsLexicalMatch).Take(limit).Select(candidate => candidate.Item).ToArray();

    private static double CosineSimilarity(float[] query, float[]? summary)
    {
        if (summary is null || query.Length != summary.Length)
            return double.NaN;

        double product = 0;
        double queryMagnitude = 0;
        double summaryMagnitude = 0;
        for (var index = 0; index < query.Length; index++)
        {
            double left = query[index];
            double right = summary[index];
            product += left * right;
            queryMagnitude += left * left;
            summaryMagnitude += right * right;
        }
        var magnitude = Math.Sqrt(queryMagnitude * summaryMagnitude);
        return magnitude == 0 ? 0 : product / magnitude;
    }

    private sealed record RecallCandidate(DiscussionRecallItem Item, bool IsLexicalMatch);

    public async Task<IReadOnlyList<DiscussionRevision>> GetHistoryAsync(
        string project, string threadId, CancellationToken cancellationToken)
    {
        await using var session = store.QuerySession();
        return await session.Query<DiscussionRevision>()
            .Where(revision => revision.Project == project && revision.ThreadId == threadId)
            .OrderBy(revision => revision.Revision)
            .ToListAsync(cancellationToken);
    }

    private static void RequireRevisionAccess(
        DiscussionRevision revision, string caller, IReadOnlyCollection<string> allowedSourceIds)
    {
        if (revision.SubmittedBy != caller || !allowedSourceIds.Contains(revision.SourceId, StringComparer.Ordinal))
            throw new DiscussionRevisionAccessException();
    }

    private static async Task LockAsync(
        IDocumentSession session, int lockNamespace, string key, CancellationToken cancellationToken)
    {
        await using var command = session.Connection.CreateCommand();
        command.CommandText = "select pg_advisory_xact_lock(@namespace, hashtext(@key))";
        command.Parameters.AddWithValue("namespace", lockNamespace);
        command.Parameters.AddWithValue("key", key);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
