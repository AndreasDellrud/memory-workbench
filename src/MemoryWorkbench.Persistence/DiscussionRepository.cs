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

public sealed class DiscussionRepository(IDocumentStore store, NpgsqlDataSource dataSource)
{
    private const int SubmissionLockNamespace = 0x4D574201;
    private const int ThreadLockNamespace = 0x4D574202;
    private const string LexicalReason = "Matching terms in the current discussion summary.";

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
                    and revision.data ->> 'SourceId' collate "C" = any(@sources)
            ),
            search as (
                select data, to_tsvector('english', data ->> 'Summary') as terms,
                    plainto_tsquery('english', @query) as keywords
                from authorized_revisions
            )
            select data ->> 'ThreadId', (data ->> 'Revision')::int, data ->> 'Summary',
                data ->> 'SourceId', data ->> 'Locator', (data ->> 'UpdatedAtUtc')::timestamptz as updated_at
            from search
            where terms @@ keywords
            order by ts_rank_cd(terms, keywords) desc, updated_at desc, data ->> 'ThreadId' collate "C"
            limit @limit
            """;
        command.Parameters.AddWithValue("project", project);
        command.Parameters.AddWithValue("query", query);
        command.Parameters.AddWithValue("limit", limit);
        command.Parameters.AddWithValue("sources", allowedSourceIds.ToArray());
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var items = new List<DiscussionRecallItem>();
        while (await reader.ReadAsync(cancellationToken))
        {
            items.Add(new DiscussionRecallItem(reader.GetString(0), reader.GetInt32(1), reader.GetString(2),
                reader.GetString(3), reader.GetString(4), reader.GetFieldValue<DateTimeOffset>(5), LexicalReason));
        }
        return items;
    }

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
