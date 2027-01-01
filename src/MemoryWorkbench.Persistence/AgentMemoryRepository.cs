using System.Data;
using JasperFx;
using Marten;
using MemoryWorkbench.Core;

namespace MemoryWorkbench.Persistence;

public sealed class AgentMemoryRepository(IDocumentStore store)
{
    public async Task<(AgentMemoryRecord Memory, bool Created, AcceptedMaintenanceRequest Maintenance)> SubmitAsync(
        AgentMemorySubmission submission,
        DateTimeOffset submittedAtUtc,
        CancellationToken cancellationToken)
    {
        var memory = AgentMemoryFactory.Create(submission, submittedAtUtc);
        await using var session = store.LightweightSession();
        await AcceptedWorkRepository.BeginCaptureAsync(session, cancellationToken);
        var existing = await session.LoadAsync<AgentMemoryRecord>(memory.Id, cancellationToken);
        if (existing is not null)
        {
            var originalTags = await GetOriginalSubmissionTagsAsync(session, existing, cancellationToken);

            var changedLink = await session.Query<MemoryHistoryEntry>()
                .Where(entry => entry.MemoryId == existing.Id && entry.OriginalRelationshipDigest != null)
                .OrderBy(entry => entry.AtUtc).ThenBy(entry => entry.Id)
                .FirstOrDefaultAsync(cancellationToken);
            if (!SameSubmission(existing, memory, originalTags, changedLink?.OriginalRelationshipDigest))
            {
                throw new MemorySubmissionConflictException(submission.SubmissionId);
            }
            var receipt = await AcceptedWorkRepository.CaptureMaintenanceAsync(session, existing,
                AcceptedMaintenanceRequest.InitialAttemptId, AcceptedMaintenanceRequest.DefaultMaxItems, cancellationToken);
            await session.SaveChangesAsync(cancellationToken);
            return (existing, false, receipt);
        }

        session.Insert(memory);
        var maintenance = await AcceptedWorkRepository.CaptureMaintenanceAsync(session, memory,
            AcceptedMaintenanceRequest.InitialAttemptId, AcceptedMaintenanceRequest.DefaultMaxItems, cancellationToken);
        session.Insert(History(
            $"{memory.Id}:submitted",
            memory,
            null,
            memory.SubmittedBy,
            "Submitted",
            "Evidence-linked agent submission retained pending bounded maintenance.",
            submittedAtUtc));
        await session.SaveChangesAsync(cancellationToken);
        return (memory, true, maintenance);
    }

    public async Task<AgentMemoryRecord?> GetAsync(string memoryId, CancellationToken cancellationToken)
    {
        await using var session = store.QuerySession();
        return await session.LoadAsync<AgentMemoryRecord>(memoryId, cancellationToken);
    }

    public async Task<IReadOnlyList<AgentMemoryRecord>> GetForProjectAsync(
        string project,
        CancellationToken cancellationToken,
        int? limit = null)
    {
        var scope = MemoryScope.Parse(project);
        ArgumentOutOfRangeException.ThrowIfLessThan(limit ?? 1, 1);
        await using var session = store.QuerySession();
        return await GetForProjectAsync(session, scope.Key, cancellationToken, limit);
    }

    private static async Task<IReadOnlyList<AgentMemoryRecord>> GetForProjectAsync(
        IQuerySession session, string project, CancellationToken cancellationToken, int? limit)
    {
        var query = session.Query<AgentMemoryRecord>()
            .Where(memory => memory.Project == project)
            .OrderBy(memory => memory.SubmittedAtUtc)
            .ThenBy(memory => memory.Id);
        return await (limit is { } maximum ? query.Take(maximum) : query).ToListAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<AgentMemoryRecord>> SearchForProjectAsync(
        string project, string? query, IReadOnlyList<string> tags, CancellationToken cancellationToken)
    {
        var scope = MemoryScope.Parse(project);
        await using var session = store.QuerySession();
        return await SearchForProjectAsync(session, scope.Key, query, tags, cancellationToken);
    }

    public async Task<(IReadOnlyList<KnowledgeCandidate> Candidates,
        IReadOnlyList<AgentMemoryRecord> Memories, IReadOnlyList<AgentMemoryRecord> Matches)> GetRankedSnapshotAsync(
        string project, string? query, IReadOnlyList<string> tags, int? recordCap, CancellationToken cancellationToken)
    {
        var scope = MemoryScope.Parse(project);
        await using var session = store.LightweightSession(new Marten.Services.SessionOptions
        {
            IsolationLevel = IsolationLevel.RepeatableRead
        });
        await session.BeginTransactionAsync(cancellationToken);
        var candidates = await WorkbenchRepository.GetCandidatesForProjectAsync(
            session, scope.Key, cancellationToken, recordCap + 1);
        var memories = await GetForProjectAsync(session, scope.Key, cancellationToken, recordCap + 1);
        var matches = candidates.Count + memories.Count > recordCap
            ? []
            : query is null && tags.Count == 0 ? memories
            : await SearchForProjectAsync(session, scope.Key, query, tags, cancellationToken);
        return (candidates, memories, matches);
    }

    private async Task<IReadOnlyList<AgentMemoryRecord>> SearchForProjectAsync(
        IQuerySession session, string project, string? query, IReadOnlyList<string> tags, CancellationToken cancellationToken)
    {
        var pattern = query is null ? null : "%" + query
            .Replace("~", "~~", StringComparison.Ordinal)
            .Replace("%", "~%", StringComparison.Ordinal)
            .Replace("_", "~_", StringComparison.Ordinal) + "%";
        using var identifiers = new Npgsql.NpgsqlCommandBuilder();
        var schema = identifiers.QuoteIdentifier(store.Options.DatabaseSchemaName);
        return await session.QueryAsync<AgentMemoryRecord>($$"""
            select memory.data
            from {{schema}}.mt_doc_agentmemoryrecord as memory
            cross join (select nullif(?, '') as query, ? as pattern, cast(? as jsonb) as tags) as filter
            cross join lateral (
                select websearch_to_tsquery('english', filter.query) as keywords,
                    to_tsvector('english', concat_ws(' ', memory.data ->> 'Text',
                        memory.data ->> 'Uncertainty', memory.data ->> 'SubmittedBy',
                        memory.data #>> '{Evidence,SourceId}', memory.data #>> '{Evidence,Locator}')) as terms,
                    exists (select 1 from (values (memory.data ->> 'Text'), (memory.data ->> 'Uncertainty'),
                        (memory.data ->> 'SubmittedBy'), (memory.data #>> '{Evidence,SourceId}'),
                        (memory.data #>> '{Evidence,Locator}')) as fields(value)
                        where fields.value ilike filter.pattern escape '~') as literal_match
            ) as search
            where memory.data ->> 'Project' = ?
                and (filter.tags = '[]'::jsonb or memory.data -> 'Tags' @> filter.tags)
                and (filter.query is null or search.terms @@ search.keywords or search.literal_match)
            order by ts_rank_cd(search.terms, search.keywords) desc nulls last,
                search.literal_match desc, (memory.data ->> 'SubmittedAtUtc')::timestamptz desc, memory.id collate "C"
            """, cancellationToken, query ?? "", pattern ?? "", System.Text.Json.JsonSerializer.Serialize(tags), project);
    }

    public async Task<IReadOnlyList<MemoryHistoryEntry>> GetHistoryAsync(
        string memoryId,
        CancellationToken cancellationToken)
    {
        await using var session = store.QuerySession();
        return await session.Query<MemoryHistoryEntry>()
            .Where(entry => entry.MemoryId == memoryId)
            .OrderBy(entry => entry.AtUtc)
            .ThenBy(entry => entry.Id)
            .ToListAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<MemoryMaintenanceRun>> GetMaintenanceRunsAsync(
        string project,
        CancellationToken cancellationToken)
    {
        var scope = MemoryScope.Parse(project);
        await using var session = store.QuerySession();
        return await session.Query<MemoryMaintenanceRun>()
            .Where(run => run.Project == scope.Key)
            .OrderByDescending(run => run.StartedAtUtc)
            .ToListAsync(cancellationToken);
    }

    public async Task<MemoryMaintenanceRun?> GetMaintenanceRunAsync(
        string runId,
        CancellationToken cancellationToken)
    {
        await using var session = store.QuerySession();
        return await session.LoadAsync<MemoryMaintenanceRun>(runId, cancellationToken);
    }

    public async Task<IReadOnlyList<MemoryVerificationAssessment>> GetVerificationAssessmentsAsync(
        string memoryId,
        CancellationToken cancellationToken)
    {
        await using var session = store.QuerySession();
        return await session.Query<MemoryVerificationAssessment>()
            .Where(assessment =>
                assessment.TargetMemoryId == memoryId || assessment.ReportMemoryId == memoryId)
            .OrderBy(assessment => assessment.ExaminedAtUtc)
            .ThenBy(assessment => assessment.Id)
            .ToListAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<MemoryVerificationAssessment>> GetVerificationAssessmentsForProjectAsync(
        string project,
        CancellationToken cancellationToken)
    {
        var scope = MemoryScope.Parse(project);
        await using var session = store.QuerySession();
        return await session.Query<MemoryVerificationAssessment>()
            .Where(assessment => assessment.Project == scope.Key)
            .OrderBy(assessment => assessment.ExaminedAtUtc)
            .ThenBy(assessment => assessment.Id)
            .ToListAsync(cancellationToken);
    }

    public Task<MemoryMaintenanceRun> RunMaintenanceAsync(
        MemoryMaintenanceCommand command,
        MemoryMaintenancePlanner planner,
        CancellationToken cancellationToken) =>
        RunMaintenanceAsync(command, planner, [], cancellationToken, null);

    public async Task<MemoryMaintenanceRun> RunMaintenanceAsync(
        MemoryMaintenanceCommand command,
        MemoryMaintenancePlanner planner,
        IReadOnlyList<TrustedVerificationExamination> examinations,
        CancellationToken cancellationToken,
        IReadOnlyList<SemanticCuratorAssessment>? semanticAssessments = null,
        IReadOnlyList<SemanticCuratorTagProposal>? tagProposals = null)
    {
        var scope = MemoryScope.Parse(command.Project);
        command = command with { Project = scope.Key };
        const int maximumAttempts = 5;
        Exception? lastConflict = null;

        for (var attempt = 1; attempt <= maximumAttempts; attempt++)
        {
            await using var session = store.IdentitySession();
            await AcceptedWorkRepository.BeginCaptureAsync(session, cancellationToken);
            var existingRun = await session.LoadAsync<MemoryMaintenanceRun>(command.RunId, cancellationToken);
            if (existingRun is not null)
            {
                return existingRun;
            }

            var records = await session.Query<AgentMemoryRecord>()
                .Where(memory => memory.Project == command.Project)
                .OrderBy(memory => memory.SubmittedAtUtc)
                .ThenBy(memory => memory.Id)
                .ToListAsync(cancellationToken);
            var existingAssessments = command.Role == MaintenanceRole.Verifier
                ? await session.Query<MemoryVerificationAssessment>()
                    .Where(assessment => assessment.Project == command.Project)
                    .OrderBy(assessment => assessment.ExaminedAtUtc)
                    .ThenBy(assessment => assessment.Id)
                    .ToListAsync(cancellationToken)
                : [];
            var plan = planner.Plan(command with { AppliedAtUtc = DateTimeOffset.UtcNow },
                records, examinations, existingAssessments, semanticAssessments, tagProposals, cancellationToken);
            var directVerifiers = command.VerifyScope
                ? plan.Assessments.ToDictionary(assessment => assessment.TargetMemoryId,
                    assessment => assessment.VerifierIdentity, StringComparer.Ordinal)
                : null;
            var completedRun = plan.Run with { CompletedAtUtc = DateTimeOffset.UtcNow };

            for (var index = 0; index < plan.Transitions.Count; index++)
            {
                var transition = plan.Transitions[index];
                session.Store(transition.After);
                session.Store(History(
                    $"{command.RunId}:{index:D4}:{transition.After.Id}",
                    transition.After,
                    command.RunId,
                    transition.TagAdvisorIdentity ?? directVerifiers?.GetValueOrDefault(transition.After.Id) ?? command.Role.ToString(),
                    command.Role.ToString(),
                    transition.Reason,
                    completedRun.CompletedAtUtc) with
                {
                    // Preserve retry identity without exposing the original link in recall.
                    OriginalRelationshipDigest = transition.Before.RelatedMemoryId == transition.After.RelatedMemoryId
                        ? null : RelationshipDigest(transition.Before),
                    AddedTags = transition.TagAdvisorIdentity is null ? null : transition.After.Tags
                });
            }

            foreach (var assessment in plan.Assessments)
            {
                session.Insert(assessment);
            }

            session.Store(completedRun);
            if (!command.VerifyScope && command.Role is (MaintenanceRole.Curator or MaintenanceRole.Verifier))
                await AcceptedWorkRepository.CompleteMaintenancePhaseAsync(session, completedRun, cancellationToken);
            try
            {
                await session.SaveChangesAsync(cancellationToken);
                return completedRun;
            }
            catch (Exception exception) when (IsMaintenanceConflict(exception))
            {
                lastConflict = exception;
                await using var query = store.QuerySession();
                var completed = await query.LoadAsync<MemoryMaintenanceRun>(command.RunId, cancellationToken);
                if (completed is not null)
                {
                    return completed;
                }

                if (attempt == maximumAttempts)
                {
                    throw;
                }
            }
        }

        throw new InvalidOperationException("The bounded maintenance retry loop ended unexpectedly.", lastConflict);
    }

    public async Task<int> MergeTagsAsync(MemoryTagMerge merge, DateTimeOffset atUtc, CancellationToken cancellationToken)
    {
        // Share the write lock with submission, maintenance, scope changes, and owner corrections.
        await using var session = store.IdentitySession();
        await AcceptedWorkRepository.BeginCaptureAsync(session, cancellationToken);
        var scope = merge.Scope.Key;
        var sourceTag = merge.SourceTag;
        var records = await session.Query<AgentMemoryRecord>()
            .Where(record => record.Project == scope
                && (record.Lifecycle == MemoryLifecycle.Active || record.Lifecycle == MemoryLifecycle.Disputed)
                && record.Authority != MemoryAuthority.OwnerCorrection
                && record.Tags.Contains(sourceTag))
            .ToListAsync(cancellationToken);
        if (records.Count == 0)
            return 0;

        var matchedIds = records.Select(record => record.Id).ToArray();
        var tagChanges = await session.Query<MemoryHistoryEntry>()
            .Where(entry => matchedIds.Contains(entry.MemoryId)
                && (entry.OriginalSubmissionTags != null || entry.AddedTags != null))
            .Select(entry => new { entry.MemoryId, entry.OriginalSubmissionTags })
            .ToListAsync(cancellationToken);
        var originalTagsById = new Dictionary<string, string[]>(StringComparer.Ordinal);
        // Backfill establishes an empty baseline. Every later merge records the same baseline.
        foreach (var tagChange in tagChanges)
            originalTagsById.TryAdd(tagChange.MemoryId, tagChange.OriginalSubmissionTags ?? []);

        var operationId = Guid.NewGuid().ToString("N");
        foreach (var record in records)
        {
            var updated = record with { Tags = merge.ReplaceTag(record.Tags) };
            session.Update(updated);
            session.Insert(History($"{record.Id}:tag-merge:{operationId}", updated, null,
                "local-operator", "MergedTags", merge.AuditReason, atUtc) with
            {
                OriginalSubmissionTags = originalTagsById.GetValueOrDefault(record.Id, record.Tags)
            });
        }

        await session.SaveChangesAsync(cancellationToken);
        return records.Count;
    }

    private static async Task<string[]> GetOriginalSubmissionTagsAsync(
        IQuerySession session, AgentMemoryRecord record, CancellationToken cancellationToken)
    {
        if (record.Tags.Length == 0)
            return [];

        var tagChange = await session.Query<MemoryHistoryEntry>()
            .FirstOrDefaultAsync(entry => entry.MemoryId == record.Id
                && (entry.OriginalSubmissionTags != null || entry.AddedTags != null), cancellationToken);
        // Backfill adds tags only to untagged records. All subsequent merges preserve that baseline.
        return tagChange is null ? record.Tags : tagChange.OriginalSubmissionTags ?? [];
    }

    public async Task<MemoryHistoryEntry> ChangeScopeAsync(
        string memoryId, MemoryScopeChange change, DateTimeOffset atUtc, CancellationToken cancellationToken)
    {
        await using var session = store.LightweightSession();
        await AcceptedWorkRepository.BeginCaptureAsync(session, cancellationToken);
        var source = await session.LoadAsync<AgentMemoryRecord>(memoryId, cancellationToken)
            ?? throw new MemoryNotFoundException(memoryId);
        if (source.Project != change.SourceScope.Key)
            throw new MemoryScopeConflictException(memoryId, change.SourceScope.Key);

        var auditId = $"{source.Id}:operator-scope-change";
        var existing = await session.LoadAsync<MemoryHistoryEntry>(auditId, cancellationToken);
        if (existing is not null)
        {
            if (existing.Transition == change.Transition && existing.Reason == change.Reason
                && existing.LinkedScope == change.TargetScope?.Key)
                return existing;
            throw new MemoryScopeChangeConflictException("This observation already has a different move or retirement recorded.");
        }

        if (!change.CanApply(source, atUtc))
            throw new MemoryScopeChangeConflictException("Only active, unexpired observations can be moved. Retirement requires an observation that has not already been superseded or excluded.");

        const string actor = "local-operator";
        AgentMemoryRecord? target = null;
        if (change.TargetScope is { } scope)
        {
            var candidates = await session.Query<AgentMemoryRecord>()
                .Where(record => record.Project == scope.Key && record.SubmissionId == source.SubmissionId)
                .OrderBy(record => record.Id)
                .ToListAsync(cancellationToken);
            target = candidates.FirstOrDefault(candidate => change.IsExactTarget(source, candidate, atUtc));
            if (target is null)
            {
                target = change.CreateTarget(source, $"memory-move-{Guid.NewGuid():N}");
                session.Insert(target);
            }

            session.Insert(History($"{target.Id}:moved-from:{source.Id}", target, null,
                actor, "MovedFromScope", change.Reason, atUtc) with
            {
                LinkedMemoryId = source.Id,
                LinkedScope = source.Project
            });
        }

        var updated = source with
        {
            Lifecycle = target is null ? MemoryLifecycle.Excluded : MemoryLifecycle.Superseded
        };
        var audit = History(auditId, updated, null, actor, change.Transition, change.Reason, atUtc) with
        {
            LinkedMemoryId = target?.Id,
            LinkedScope = target?.Project
        };
        session.Update(updated);
        session.Insert(audit);
        await session.SaveChangesAsync(cancellationToken);
        return audit;
    }

    internal static async Task LockOwnerPublicationAsync(
        IDocumentSession session, string project, CancellationToken cancellationToken, bool shared = false)
    {
        await using var command = session.Connection.CreateCommand();
        command.CommandText = shared
            ? "select pg_advisory_xact_lock_shared(hashtextextended(@scope, 0))"
            : "select pg_advisory_xact_lock(hashtextextended(@scope, 0))";
        command.Parameters.AddWithValue("scope", "memory-workbench:owner-publication:" + project);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<AgentMemoryRecord> ApplyOwnerCorrectionAsync(
        OwnerMemoryCorrection correction,
        DateTimeOffset correctedAtUtc,
        CancellationToken cancellationToken)
    {
        var ownerCorrection = AgentMemoryFactory.CreateOwnerCorrection(correction, correctedAtUtc);
        await using var session = store.LightweightSession();
        await AcceptedWorkRepository.BeginCaptureAsync(session, cancellationToken);
        await LockOwnerPublicationAsync(session, ownerCorrection.Project, cancellationToken);
        var existing = await session.LoadAsync<AgentMemoryRecord>(ownerCorrection.Id, cancellationToken);
        var records = await GetForProjectAsync(session, ownerCorrection.Project, cancellationToken, null);
        var facts = new OwnerFactIndex(records, cancellationToken);
        if (existing?.Decision?.Disposition != FactDisposition.Forget
            && (facts.IsForgotten(correction.TargetMemoryId) || facts.IsForgotten(ownerCorrection.Id)))
            throw new ForgottenMemoryException();
        if (existing is not null)
        {
            var history = await session.LoadAsync<MemoryHistoryEntry>($"{existing.Id}:owner-correction", cancellationToken);
            if (!SameSubmission(existing, ownerCorrection, existing.Tags)
                || history?.Reason != correction.Reason.Trim()
                || existing.Decision?.RequestDigest != correction.Decision?.RequestDigest)
            {
                throw new MemorySubmissionConflictException(correction.SubmissionId);
            }

            return existing;
        }

        var target = await session.LoadAsync<AgentMemoryRecord>(correction.TargetMemoryId, cancellationToken)
            ?? throw new MemoryNotFoundException(correction.TargetMemoryId);
        if (!string.Equals(target.Project, ownerCorrection.Project, StringComparison.Ordinal))
        {
            throw new MemoryScopeConflictException(correction.TargetMemoryId, ownerCorrection.Project);
        }

        if (target.Lifecycle == MemoryLifecycle.Superseded || target.SupersededByMemoryId is not null
            || target.Lifecycle == MemoryLifecycle.Excluded)
        {
            throw new StaleMemoryCorrectionException(target.Id, target.SupersededByMemoryId);
        }

        if (correction.Decision is { } decision)
        {
            var alreadyBound = false;
            foreach (var record in records)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (record.FactKey != decision.FactKey)
                    continue;
                if (record.Decision?.Disposition == FactDisposition.Forget)
                    throw new ForgottenMemoryException();
                if (record.Id != target.Id && record.Authority == MemoryAuthority.OwnerCorrection
                    && record.Lifecycle == MemoryLifecycle.Active)
                    alreadyBound = true;
            }
            if (decision.ExpectedRevision != OwnerFactIndex.Revision(target)
                || target.Lifecycle != MemoryLifecycle.Active
                || target.ValidUntilUtc <= correctedAtUtc
                || target.Kind is not (AgentMemoryKind.Observation or AgentMemoryKind.ReportedOutcome or AgentMemoryKind.Correction)
                || facts.Blocks(target)
                || OwnerFactIndex.ConflictsWithOtherFact(records, ownerCorrection, target, cancellationToken)
                || target.Decision is { } binding && binding.FactKey != decision.FactKey
                || alreadyBound)
                throw new StaleMemoryCorrectionException(target.Id, target.SupersededByMemoryId);
            if (decision.EffectiveAtUtc > correctedAtUtc
                || decision.Disposition == FactDisposition.Transition && target.ValidUntilUtc < decision.EffectiveAtUtc
                || target.Decision is { } prior && decision.EffectiveAtUtc <= prior.EffectiveAtUtc)
                throw new ArgumentException("Effective time must be newer than the prior decision and no later than recording.");
            if (decision.Disposition != FactDisposition.Forget
                && (OwnerFactIndex.ReusesEvidence(records, target, ownerCorrection.Evidence, cancellationToken)
                    || AgentMemoryFactory.CanonicalText(target.Text) == AgentMemoryFactory.CanonicalText(ownerCorrection.Text)))
                throw new ArgumentException("A replacement requires distinct evidence and changed content.");
        }

        var superseded = target with
        {
            Lifecycle = MemoryLifecycle.Superseded,
            PriorDisposition = correction.Decision?.Disposition,
            EffectiveUntilUtc = correction.Decision?.Disposition == FactDisposition.Transition
                ? correction.Decision.EffectiveAtUtc : null,
            SupersededByMemoryId = ownerCorrection.Id
        };
        session.Update(superseded);
        session.Insert(ownerCorrection);
        var after = new OwnerFactIndex(records.Select(item => item.Id == target.Id ? superseded : item)
            .Append(ownerCorrection), cancellationToken);
        foreach (var retained in after.RebindDuplicates(records, facts, correctedAtUtc, cancellationToken))
        {
            session.Update(retained);
            session.Insert(History($"{ownerCorrection.Id}:duplicate:{retained.Id}", retained, null,
                "Curator", "DuplicateRebound", "Independent evidence retained after a shared locator was bound.",
                correctedAtUtc));
        }
        session.Insert(History(
            $"{ownerCorrection.Id}:owner-correction",
            ownerCorrection,
            null,
            correction.OwnerIdentity.Trim(),
            correction.Decision?.Disposition.ToString() ?? "OwnerCorrection",
            correction.Reason.Trim(),
            correctedAtUtc));
        session.Insert(History(
            $"{ownerCorrection.Id}:superseded:{target.Id}",
            superseded,
            null,
            correction.OwnerIdentity.Trim(),
            correction.Decision?.Disposition.ToString() ?? "SupersededByOwnerCorrection",
            correction.Reason.Trim(),
            correctedAtUtc));
        await session.SaveChangesAsync(cancellationToken);
        return ownerCorrection;
    }

    private static MemoryHistoryEntry History(
        string id,
        AgentMemoryRecord memory,
        string? runId,
        string actor,
        string transition,
        string reason,
        DateTimeOffset atUtc) => new()
        {
            Id = id,
            MemoryId = memory.Id,
            RunId = runId,
            Actor = actor,
            Transition = transition,
            Reason = reason,
            AtUtc = atUtc,
            Lifecycle = memory.Lifecycle,
            Verification = memory.Verification
        };

    private static string RelationshipDigest(AgentMemoryRecord record) =>
        OwnerFactIndex.Digest(System.Text.Json.JsonSerializer.Serialize(record.RelatedMemoryId));

    private static bool SameSubmission(AgentMemoryRecord left, AgentMemoryRecord right, string[] originalTags,
        string? originalRelationshipDigest = null) =>
        string.Equals(left.SubmissionId, right.SubmissionId, StringComparison.Ordinal)
        && string.Equals(left.Project, right.Project, StringComparison.Ordinal)
        && string.Equals(left.Text, right.Text, StringComparison.Ordinal)
        && string.Equals(left.SubmittedBy, right.SubmittedBy, StringComparison.Ordinal)
        && left.Kind == right.Kind
        && left.Authority == right.Authority
        && left.FactKey == right.FactKey
        && Equals(left.Evidence, right.Evidence)
        && originalTags.SequenceEqual(right.Tags, StringComparer.Ordinal)
        && string.Equals(left.Uncertainty, right.Uncertainty, StringComparison.Ordinal)
        && (originalRelationshipDigest ?? RelationshipDigest(left)) == RelationshipDigest(right)
        && left.VerificationOutcome == right.VerificationOutcome
        && left.ValidUntilUtc == right.ValidUntilUtc;

    private static bool IsMaintenanceConflict(Exception exception) =>
        exception is ConcurrencyException or DocumentAlreadyExistsException
        || exception is AggregateException aggregate
            && aggregate.InnerExceptions.Count > 0
            && aggregate.InnerExceptions.All(IsMaintenanceConflict);
}

public sealed class MemorySubmissionConflictException(string submissionId)
    : Exception($"Submission id '{submissionId}' was already used for different memory content.");

public sealed class MemoryNotFoundException(string memoryId)
    : Exception($"Memory '{memoryId}' does not exist.");

public sealed class MemoryScopeConflictException(string memoryId, string scope)
    : Exception($"Memory '{memoryId}' does not belong to exact scope '{scope}'.");

public sealed class StaleMemoryCorrectionException(string memoryId, string? successorMemoryId)
    : Exception(successorMemoryId is null
        ? $"Memory '{memoryId}' is already non-current. Refresh before correcting current memory."
        : $"Memory '{memoryId}' was already superseded by '{successorMemoryId}'. Refresh before correcting current memory.");

public sealed class MemoryScopeChangeConflictException(string message) : Exception(message);

public sealed class ForgottenMemoryException() : Exception("The owner withdrew this fact.");
