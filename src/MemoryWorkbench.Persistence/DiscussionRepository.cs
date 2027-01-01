using Marten;
using MemoryWorkbench.Core;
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
    private const double MinimumSemanticSimilarity = 0.70;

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

    public Task<IReadOnlyList<DiscussionRecallItem>> RecallAsync(
        string project, string query, int limit, IReadOnlyCollection<string> allowedSourceIds,
        CancellationToken cancellationToken) =>
        RecallCoreAsync(project, query, limit, allowedSourceIds.ToArray(), cancellationToken);

    public Task<IReadOnlyList<DiscussionRecallItem>> RecallAsync(
        string project, string query, int limit, CancellationToken cancellationToken) =>
        RecallCoreAsync(project, query, limit, null, cancellationToken);

    private async Task<IReadOnlyList<DiscussionRecallItem>> RecallCoreAsync(
        string project, string query, int limit, string[]? allowedSourceIds, CancellationToken cancellationToken)
    {
        if (allowedSourceIds is { Length: 0 }) return [];
        if (embeddingProvider is null)
            return await RecallCurrentAsync(project, query, limit, allowedSourceIds, cancellationToken);

        // Reserve time for HTTP serialization. If PostgreSQL cannot confirm the heads,
        // abstain rather than returning stale citations.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromMilliseconds(235));
        try
        {
            var result = await RecallCurrentAsync(project, query, limit, allowedSourceIds, deadline.Token);
            deadline.Token.ThrowIfCancellationRequested();
            return result;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            return [];
        }
    }

    // Exercise schema initialization and the lexical query with no authorized sources.
    public async Task WarmRecallAsync(CancellationToken cancellationToken)
    {
        await RecallCurrentAsync("", "warmup", 1, [], cancellationToken);
        // Exercise the publication transaction before the first timed request.
        // Empty identifiers cannot be submitted. No result is published or cached.
        await using var session = store.LightweightSession();
        await session.BeginTransactionAsync(cancellationToken);
        var key = ThreadKey("", "");
        if (!await TryLockForPublicationAsync(session, key, cancellationToken))
            throw new InvalidOperationException("Discussion recall warmup could not acquire its thread lock.");
        await AgentMemoryRepository.LockOwnerPublicationAsync(session, "", cancellationToken, shared: true);
        await ReadOwnerFactsAsync(session.Connection, "", cancellationToken);
        await session.LoadAsync<DiscussionThreadHead>(key, cancellationToken);
        await session.LoadAsync<DiscussionRevision>("", cancellationToken);
    }

    private async Task<IReadOnlyList<DiscussionRecallItem>> RecallCurrentAsync(
        string project, string query, int limit, string[]? allowedSourceIds, CancellationToken cancellationToken)
    {
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        try
        {
            await store.Storage.Database.EnsureStorageExistsAsync(typeof(DiscussionRevision), cancellationToken);
            await store.Storage.Database.EnsureStorageExistsAsync(typeof(DiscussionThreadHead), cancellationToken);
        }
        catch (Marten.Exceptions.MartenSchemaException ex) when (
            cancellationToken.IsCancellationRequested && ex.InnerException is OperationCanceledException)
        {
            // Marten wraps cancellation during first-use schema creation.
            throw new OperationCanceledException("Recall schema initialization was canceled.", ex, cancellationToken);
        }
        var candidates = await ReadRecallCandidatesAsync(project, query, limit, allowedSourceIds, cancellationToken);
        var lexical = LexicalMatches(candidates, limit);
        if (embeddingProvider is null || candidates.Count is 0 or > MaximumSemanticCandidates || lexical.Count == limit)
            return lexical;

        var remaining = TimeSpan.FromMilliseconds(220) - System.Diagnostics.Stopwatch.GetElapsedTime(started);
        if (remaining <= TimeSpan.Zero) return lexical;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(remaining);
        IReadOnlyList<DiscussionRecallItem> semantic;
        try
        {
            var snapshotKey = AcceptedWorkIdentity.Hash(new
            {
                project,
                grants = allowedSourceIds?.Order(StringComparer.Ordinal),
                heads = candidates.Select(c => new { c.Item.ThreadId, c.Item.SourceId, c.Item.Revision, c.Item.Summary }),
            });
            semantic = await RankSemanticAsync(embeddingProvider, query, candidates, limit - lexical.Count, snapshotKey, budget.Token);
            if (budget.IsCancellationRequested) semantic = [];
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && budget.IsCancellationRequested)
        {
            semantic = [];
        }
        cancellationToken.ThrowIfCancellationRequested();

        // Reconfirm the current authorized heads even when inference timed out.
        var current = await ReadRecallCandidatesAsync(project, query, limit, allowedSourceIds, cancellationToken);
        return candidates.SequenceEqual(current) ? lexical.Concat(semantic).ToArray() : LexicalMatches(current, limit);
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
        var unique = candidates.DistinctBy(item => item.ThreadId, StringComparer.Ordinal).ToArray();
        var threadKeys = unique.ToDictionary(item => item.ThreadId, item => ThreadKey(project, item.ThreadId),
            StringComparer.Ordinal);
        foreach (var key in threadKeys.Values.Order(StringComparer.Ordinal))
        {
            if (!await TryLockForPublicationAsync(session, key, cancellationToken))
            {
                await write([], cancellationToken);
                return;
            }
        }

        // Hold the exact scope through publication so a decision cannot
        // commit between the final check and the write.
        await AgentMemoryRepository.LockOwnerPublicationAsync(session, project, cancellationToken, shared: true);
        var facts = await ReadOwnerFactsAsync(session.Connection, project, cancellationToken);
        var current = new List<DiscussionRecallItem>(candidates.Count);
        foreach (var candidate in unique)
        {
            var head = await session.LoadAsync<DiscussionThreadHead>(threadKeys[candidate.ThreadId], cancellationToken);
            if (head is null || head.IsRetired)
                continue;

            var revision = await LoadCurrentAsync(session, head, cancellationToken);
            if (revision.Revision == candidate.Revision &&
                !facts.Blocks(revision.Summary, revision.SourceId, revision.Locator))
                current.Add(candidate);
        }
        await write(current, cancellationToken);
    }

    private static async Task<IReadOnlyList<DiscussionRecallItem>> RankSemanticAsync(
        ILocalEmbeddingProvider provider, string query, IReadOnlyList<RecallCandidate> candidates, int limit, string snapshotKey,
        CancellationToken cancellationToken)
    {
        var texts = new List<string>(candidates.Count + 1) { query };
        texts.AddRange(candidates.Select(candidate => candidate.Item.Summary));
        var vectors = await provider.EncodeAsync(texts, cancellationToken, snapshotKey);
        if (vectors is null || vectors.Length != texts.Count || vectors[0] is not { Length: > 0 } queryVector)
            return [];

        var semantic = new List<(DiscussionRecallItem Item, double Similarity)>();
        for (var index = 0; index < candidates.Count; index++)
        {
            var candidate = candidates[index];
            var similarity = CosineSimilarity(queryVector, vectors[index + 1]);
            if (!double.IsFinite(similarity))
                return [];

            if (!candidate.IsLexicalMatch && similarity >= 0.50)
                semantic.Add((candidate.Item with { Reason = SemanticReason }, similarity));
        }

        var ranked = semantic.OrderByDescending(match => match.Similarity).ToArray();
        if (ranked.Length > 0 && ranked[0].Similarity < MinimumSemanticSimilarity)
        {
            var score = await provider.AnswerabilityAsync(query, ranked[0].Item.Summary, cancellationToken);
            return score is >= 3.0f ? [ranked[0].Item] : [];
        }
        return ranked.TakeWhile(match => match.Similarity >= MinimumSemanticSimilarity)
            .Take(limit)
            .Select(match => match.Item)
            .ToArray();
    }

    private async Task<List<RecallCandidate>> ReadRecallCandidatesAsync(
        string project, string query, int limit, string[]? allowedSourceIds,
        CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        // Keep the ranking and exclusions in one snapshot. A transaction-local
        // cursor ranks once and bounds transfer even with a long excluded prefix.
        await using var snapshot = await connection.BeginTransactionAsync(
            System.Data.IsolationLevel.RepeatableRead, cancellationToken);
        await using var command = connection.CreateCommand();
        using var identifiers = new NpgsqlCommandBuilder();
        var schema = identifiers.QuoteIdentifier(store.Options.DatabaseSchemaName);
        command.CommandText = $$"""
            declare ranked_heads no scroll cursor for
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
            """;
        command.Parameters.AddWithValue("project", project);
        command.Parameters.AddWithValue("query", query);
        command.Parameters.AddWithValue("include_semantic", embeddingProvider is not null);
        var capacity = embeddingProvider is null ? limit : Math.Max(limit, MaximumSemanticCandidates + 1);
        command.Parameters.AddWithValue("all_sources", allowedSourceIds is null);
        command.Parameters.AddWithValue("sources", allowedSourceIds ?? []);
        await command.ExecuteNonQueryAsync(cancellationToken);
        var facts = await ReadOwnerFactsAsync(connection, project, cancellationToken);
        var items = new List<RecallCandidate>();
        const int batchSize = 64;
        command.Parameters.Clear();
        command.CommandText = $"fetch forward {batchSize} from ranked_heads";
        while (items.Count < capacity)
        {
            var count = 0;
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (items.Count < capacity && await reader.ReadAsync(cancellationToken))
            {
                cancellationToken.ThrowIfCancellationRequested();
                count++;
                var item = new DiscussionRecallItem(reader.GetString(0), reader.GetInt32(1), reader.GetString(2),
                    reader.GetString(3), reader.GetString(4), reader.GetFieldValue<DateTimeOffset>(5), LexicalReason);
                if (!facts.Blocks(item.Summary, item.SourceId, item.Locator))
                    items.Add(new RecallCandidate(item, reader.GetBoolean(6)));
            }
            if (count < batchSize)
                break;
        }
        return items;
    }

    private async Task<OwnerFactIndex> ReadOwnerFactsAsync(
        NpgsqlConnection connection, string project, CancellationToken cancellationToken)
    {
        // Follow only owner targets and reciprocal supersession links. UNION
        // terminates cycles. Never promote replay descendants to bindings.
        using var identifiers = new NpgsqlCommandBuilder();
        var table = identifiers.QuoteIdentifier(store.Options.DatabaseSchemaName) + ".mt_doc_agentmemoryrecord";
        await using var command = connection.CreateCommand();
        command.CommandText = "select to_regclass(@table) is not null";
        command.Parameters.AddWithValue("table", table);
        if (await command.ExecuteScalarAsync(cancellationToken) is false)
            return OwnerFactIndex.ForDiscussion([], cancellationToken);

        command.CommandText = $$"""
            with recursive bindings as (
                select id, data from {{table}}
                where data ->> 'Project' collate "C" = @project and data ->> 'Authority' = @authority
                union
                select prior.id, prior.data from bindings b
                join {{table}} prior on prior.id = b.data ->> 'RelatedMemoryId'
                where prior.data ->> 'Project' collate "C" = @project
                    and (b.data ->> 'Authority' = @authority or prior.data ->> 'SupersededByMemoryId' = b.id)
            )
            select data from bindings
            union all
            select data from {{table}}
            where data ->> 'Project' collate "C" = @project
                and data ->> 'DuplicateOfMemoryId' in (select id from bindings)
                and id not in (select id from bindings)
            """;
        command.Parameters.AddWithValue("project", project);
        command.Parameters.AddWithValue("authority", ((int)MemoryAuthority.OwnerCorrection).ToString(
            System.Globalization.CultureInfo.InvariantCulture));
        await using var rows = await command.ExecuteReaderAsync(cancellationToken);
        var records = new List<AgentMemoryRecord>();
        while (await rows.ReadAsync(cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            records.Add(System.Text.Json.JsonSerializer.Deserialize<AgentMemoryRecord>(rows.GetString(0))!);
        }
        return OwnerFactIndex.ForDiscussion(records, cancellationToken);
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

    private static async Task<bool> TryLockForPublicationAsync(
        IDocumentSession session, string key, CancellationToken cancellationToken)
    {
        await using var command = session.Connection.CreateCommand();
        command.CommandText = "select pg_try_advisory_xact_lock_shared(@namespace, hashtext(@key))";
        command.Parameters.AddWithValue("namespace", ThreadLockNamespace);
        command.Parameters.AddWithValue("key", key);
        return await command.ExecuteScalarAsync(cancellationToken) is true;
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
