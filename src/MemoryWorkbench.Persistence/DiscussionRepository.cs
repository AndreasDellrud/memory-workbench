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
    string Summary, string SourceId, string Locator, string SubmittedBy, DateTimeOffset UpdatedAtUtc,
    bool CorrectedByOperator = false)
{
    internal bool Matches(DiscussionRevisionSubmission submission) =>
        !CorrectedByOperator && Project == submission.Project && ThreadId == submission.ThreadId
        && Revision - 1 == submission.ExpectedRevision && SubmissionId == submission.SubmissionId
        && Summary == submission.Summary && SourceId == submission.SourceId
        && Locator == submission.Locator && SubmittedBy == submission.SubmittedBy;

    internal DiscussionRevisionReceipt Receipt => new(Project, ThreadId, Revision, SubmissionId);
}

public sealed record DiscussionThreadHead(string Id, string Project, string RevisionId, bool IsRetired = false);

public sealed record DiscussionThreadInspection(
    string Project, string ThreadId, bool IsRetired, DiscussionRevision CurrentRevision,
    IReadOnlyList<DiscussionRevision> HistoricalRevisions);

public sealed record ForgottenDiscussionThread(string Id);
public sealed record ForgottenDiscussionSubmission(string Id);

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

        var threadKey = ThreadKey(submission.Project, submission.ThreadId);
        var submissionKey = SubmissionKey(submission.Project, submission.SubmissionId);
        await using var session = store.LightweightSession();
        await session.BeginTransactionAsync(cancellationToken);
        // Every writer acquires the submission lock before the thread lock.
        await LockAsync(session, SubmissionLockNamespace, submissionKey, cancellationToken);
        await LockAsync(session, ThreadLockNamespace, threadKey, cancellationToken);

        if (await session.LoadAsync<ForgottenDiscussionThread>(threadKey, cancellationToken) is not null)
            throw new DiscussionRevisionConflictException();

        var existing = await session.LoadAsync<DiscussionRevision>(submissionKey, cancellationToken);
        if (existing is not null)
        {
            RequireRevisionAccess(existing, submission.SubmittedBy, allowedSourceIds);
            return existing.Matches(submission) ? existing.Receipt : throw new DiscussionRevisionConflictException();
        }
        await RequireUnusedSubmissionAsync(session, submissionKey, cancellationToken);

        var head = await session.LoadAsync<DiscussionThreadHead>(threadKey, cancellationToken);
        var currentRevision = 0;
        if (head is not null)
        {
            var current = await LoadCurrentAsync(session, head, cancellationToken);
            RequireRevisionAccess(current, submission.SubmittedBy, allowedSourceIds);
            if (head.IsRetired)
                throw new DiscussionRevisionConflictException();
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

    public async Task<DiscussionThreadInspection?> InspectAsync(
        string project, string threadId, CancellationToken cancellationToken)
    {
        var threadKey = ThreadKey(project, threadId);
        await using var session = store.LightweightSession();
        await session.BeginTransactionAsync(cancellationToken);
        await LockAsync(session, ThreadLockNamespace, threadKey, cancellationToken);

        var head = await session.LoadAsync<DiscussionThreadHead>(threadKey, cancellationToken);
        if (head is null)
            return null;

        var history = await ReadHistoryAsync(session, project, threadId, cancellationToken);
        var current = history.Single(revision => revision.Id == head.RevisionId);
        return new DiscussionThreadInspection(project, threadId, head.IsRetired, current,
            history.Where(revision => revision.Id != head.RevisionId).ToArray());
    }

    public async Task<DiscussionRevisionReceipt?> CorrectAsync(
        string project, string threadId, int expectedRevision, string submissionId, string summary,
        CancellationToken cancellationToken)
    {
        var threadKey = ThreadKey(project, threadId);
        var submissionKey = SubmissionKey(project, submissionId);
        await using var session = store.LightweightSession();
        await session.BeginTransactionAsync(cancellationToken);
        await LockAsync(session, SubmissionLockNamespace, submissionKey, cancellationToken);
        await LockAsync(session, ThreadLockNamespace, threadKey, cancellationToken);

        var head = await session.LoadAsync<DiscussionThreadHead>(threadKey, cancellationToken);
        if (head is null)
            return null;

        var existing = await session.LoadAsync<DiscussionRevision>(submissionKey, cancellationToken);
        if (existing is not null)
        {
            if (existing.CorrectedByOperator && existing.ThreadId == threadId
                && existing.Revision - 1 == expectedRevision && existing.Summary == summary)
                return existing.Receipt;
            throw new DiscussionRevisionConflictException();
        }
        await RequireUnusedSubmissionAsync(session, submissionKey, cancellationToken);

        var current = await LoadCurrentAsync(session, head, cancellationToken);
        if (head.IsRetired || current.Revision != expectedRevision || current.Revision == int.MaxValue)
            throw new DiscussionRevisionConflictException();

        var correction = current with
        {
            Id = submissionKey,
            Revision = current.Revision + 1,
            SubmissionId = submissionId,
            Summary = summary,
            UpdatedAtUtc = DateTimeOffset.UtcNow,
            CorrectedByOperator = true
        };
        session.Insert(correction);
        session.Store(head with { RevisionId = correction.Id });
        await session.SaveChangesAsync(cancellationToken);
        return correction.Receipt;
    }

    public async Task<bool> RetireAsync(
        string project, string threadId, int expectedRevision, CancellationToken cancellationToken)
    {
        var threadKey = ThreadKey(project, threadId);
        await using var session = store.LightweightSession();
        await session.BeginTransactionAsync(cancellationToken);
        await LockAsync(session, ThreadLockNamespace, threadKey, cancellationToken);

        var head = await session.LoadAsync<DiscussionThreadHead>(threadKey, cancellationToken);
        if (head is null)
            return false;

        var current = await LoadCurrentAsync(session, head, cancellationToken);
        if (current.Revision != expectedRevision)
            throw new DiscussionRevisionConflictException();
        if (head.IsRetired)
            return true;

        session.Store(head with { IsRetired = true });
        await session.SaveChangesAsync(cancellationToken);
        return true;
    }

    public async Task<bool> ForgetAsync(
        string project, string threadId, int expectedRevision, bool expectedRetired,
        CancellationToken cancellationToken)
    {
        var threadKey = ThreadKey(project, threadId);
        await using var session = store.LightweightSession();
        await session.BeginTransactionAsync(cancellationToken);
        await LockAsync(session, ThreadLockNamespace, threadKey, cancellationToken);

        var head = await session.LoadAsync<DiscussionThreadHead>(threadKey, cancellationToken);
        if (head is null)
            return false;

        var current = await LoadCurrentAsync(session, head, cancellationToken);
        if (current.Revision != expectedRevision || head.IsRetired != expectedRetired)
            throw new DiscussionRevisionConflictException();

        var history = await ReadHistoryAsync(session, project, threadId, cancellationToken);
        foreach (var revision in history)
        {
            session.Insert(new ForgottenDiscussionSubmission(revision.Id));
            session.Delete<DiscussionRevision>(revision.Id);
        }
        session.Insert(new ForgottenDiscussionThread(threadKey));
        session.Delete<DiscussionThreadHead>(threadKey);
        await session.SaveChangesAsync(cancellationToken);
        return true;
    }

    public async Task<IReadOnlyList<DiscussionRecallItem>> RecallAsync(
        string project, string query, int limit, IReadOnlyCollection<string> allowedSourceIds,
        CancellationToken cancellationToken)
    {
        if (allowedSourceIds.Count == 0) return [];
        return await RecallCoreAsync(project, query, limit, allowedSourceIds.ToArray(), cancellationToken);
    }

    public Task<IReadOnlyList<DiscussionRecallItem>> RecallAsync(
        string project, string query, int limit, CancellationToken cancellationToken) =>
        RecallCoreAsync(project, query, limit, null, cancellationToken);

    private async Task<IReadOnlyList<DiscussionRecallItem>> RecallCoreAsync(
        string project, string query, int limit, string[]? allowedSourceIds, CancellationToken cancellationToken)
    {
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

    public async Task WithCurrentRecallAsync(
        string project, IReadOnlyList<DiscussionRecallItem> candidates,
        Func<IReadOnlyList<DiscussionRecallItem>, CancellationToken, Task> write, CancellationToken cancellationToken)
    {
        if (candidates.Count == 0)
        {
            await write([], cancellationToken);
            return;
        }

        await using var session = store.LightweightSession();
        await session.BeginTransactionAsync(cancellationToken);
        var threadKeys = candidates.ToDictionary(item => item.ThreadId, item => ThreadKey(project, item.ThreadId),
            StringComparer.Ordinal);
        foreach (var key in threadKeys.Values.Order(StringComparer.Ordinal))
            await LockAsync(session, ThreadLockNamespace, key, cancellationToken, shared: true);

        var current = new List<DiscussionRecallItem>(candidates.Count);
        foreach (var candidate in candidates)
        {
            var head = await session.LoadAsync<DiscussionThreadHead>(threadKeys[candidate.ThreadId], cancellationToken);
            if (head is null || head.IsRetired)
                continue;

            var revision = await LoadCurrentAsync(session, head, cancellationToken);
            if (revision.Revision == candidate.Revision)
                current.Add(candidate);
        }
        await write(current, cancellationToken);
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
        string project, string query, int limit, string[]? allowedSourceIds,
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
                    and head.data ->> 'IsRetired' is distinct from 'true'
                    and revision.data ->> 'Project' collate "C" = @project
                    and (@all_sources or revision.data ->> 'SourceId' collate "C" = any(@sources))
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
        command.Parameters.AddWithValue("all_sources", allowedSourceIds is null);
        command.Parameters.AddWithValue("sources", allowedSourceIds ?? []);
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
        return await ReadHistoryAsync(session, project, threadId, cancellationToken);
    }

    private static async Task<IReadOnlyList<DiscussionRevision>> ReadHistoryAsync(
        IQuerySession session, string project, string threadId, CancellationToken cancellationToken) =>
        await session.Query<DiscussionRevision>()
            .Where(revision => revision.Project == project && revision.ThreadId == threadId)
            .OrderBy(revision => revision.Revision)
            .ToListAsync(cancellationToken);

    private static async Task<DiscussionRevision> LoadCurrentAsync(
        IQuerySession session, DiscussionThreadHead head, CancellationToken cancellationToken) =>
        await session.LoadAsync<DiscussionRevision>(head.RevisionId, cancellationToken)
        ?? throw new InvalidOperationException("The discussion head references a missing revision.");

    private static async Task RequireUnusedSubmissionAsync(
        IQuerySession session, string submissionKey, CancellationToken cancellationToken)
    {
        // Check after checking the revision so a concurrent forget cannot clear both checks.
        if (await session.LoadAsync<ForgottenDiscussionSubmission>(submissionKey, cancellationToken) is not null)
            throw new DiscussionRevisionConflictException();
    }

    private static string ThreadKey(string project, string threadId) =>
        AcceptedWorkIdentity.Hash(new { Project = project, ThreadId = threadId });

    private static string SubmissionKey(string project, string submissionId) =>
        AcceptedWorkIdentity.Hash(new { Project = project, SubmissionId = submissionId });

    private static void RequireRevisionAccess(
        DiscussionRevision revision, string caller, IReadOnlyCollection<string> allowedSourceIds)
    {
        if (revision.SubmittedBy != caller || !allowedSourceIds.Contains(revision.SourceId, StringComparer.Ordinal))
            throw new DiscussionRevisionAccessException();
    }

    private static async Task LockAsync(
        IDocumentSession session, int lockNamespace, string key, CancellationToken cancellationToken, bool shared = false)
    {
        await using var command = session.Connection.CreateCommand();
        command.CommandText = shared
            ? "select pg_advisory_xact_lock_shared(@namespace, hashtext(@key))"
            : "select pg_advisory_xact_lock(@namespace, hashtext(@key))";
        command.Parameters.AddWithValue("namespace", lockNamespace);
        command.Parameters.AddWithValue("key", key);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
