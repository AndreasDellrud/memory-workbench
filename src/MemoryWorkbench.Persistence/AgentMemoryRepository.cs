using JasperFx;
using Marten;
using MemoryWorkbench.Core;

namespace MemoryWorkbench.Persistence;

public sealed class AgentMemoryRepository(IDocumentStore store)
{
    public async Task<(AgentMemoryRecord Memory, bool Created)> SubmitAsync(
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
            if (!SameSubmission(existing, memory))
            {
                throw new MemorySubmissionConflictException(submission.SubmissionId);
            }
            // Existing pre-cutover memory is not silently enrolled as accepted runtime work.
            return (existing, false);
        }

        session.Insert(memory);
        await AcceptedWorkRepository.CaptureMaintenanceAsync(session, memory, "submission", 100, cancellationToken);
        session.Insert(History(
            $"{memory.Id}:submitted",
            memory,
            null,
            memory.SubmittedBy,
            "Submitted",
            "Evidence-linked agent submission retained pending bounded maintenance.",
            submittedAtUtc));
        try
        {
            await session.SaveChangesAsync(cancellationToken);
            return (memory, true);
        }
        catch (DocumentAlreadyExistsException)
        {
            return await ResolveConcurrentSubmissionAsync(memory, cancellationToken);
        }
        catch (ConcurrencyException)
        {
            return await ResolveConcurrentSubmissionAsync(memory, cancellationToken);
        }
        catch (AggregateException exception) when (
            exception.InnerExceptions.Count > 0
            && exception.InnerExceptions.All(inner =>
                inner is DocumentAlreadyExistsException or ConcurrencyException))
        {
            return await ResolveConcurrentSubmissionAsync(memory, cancellationToken);
        }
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
        var query = session.Query<AgentMemoryRecord>()
            .Where(memory => memory.Project == scope.Key)
            .OrderBy(memory => memory.SubmittedAtUtc)
            .ThenBy(memory => memory.Id);
        return await (limit is { } maximum ? query.Take(maximum) : query).ToListAsync(cancellationToken);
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
        RunMaintenanceAsync(command, planner, [], cancellationToken);

    public async Task<MemoryMaintenanceRun> RunMaintenanceAsync(
        MemoryMaintenanceCommand command,
        MemoryMaintenancePlanner planner,
        IReadOnlyList<TrustedVerificationExamination> examinations,
        CancellationToken cancellationToken)
    {
        var scope = MemoryScope.Parse(command.Project);
        command = command with { Project = scope.Key };
        const int maximumAttempts = 5;
        Exception? lastConflict = null;

        for (var attempt = 1; attempt <= maximumAttempts; attempt++)
        {
            await using var session = store.LightweightSession();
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
            var plan = planner.Plan(command, records, examinations, existingAssessments);
            var completedRun = plan.Run with { CompletedAtUtc = DateTimeOffset.UtcNow };

            for (var index = 0; index < plan.Transitions.Count; index++)
            {
                var transition = plan.Transitions[index];
                session.Store(transition.After);
                session.Store(History(
                    $"{command.RunId}:{index:D4}:{transition.After.Id}",
                    transition.After,
                    command.RunId,
                    command.Role.ToString(),
                    command.Role.ToString(),
                    transition.Reason,
                    completedRun.CompletedAtUtc));
            }

            foreach (var assessment in plan.Assessments)
            {
                session.Insert(assessment);
            }

            session.Store(completedRun);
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

    public async Task<AgentMemoryRecord> ApplyOwnerCorrectionAsync(
        OwnerMemoryCorrection correction,
        DateTimeOffset correctedAtUtc,
        CancellationToken cancellationToken)
    {
        var ownerCorrection = AgentMemoryFactory.CreateOwnerCorrection(correction, correctedAtUtc);
        await using var session = store.LightweightSession();
        var existing = await session.LoadAsync<AgentMemoryRecord>(ownerCorrection.Id, cancellationToken);
        if (existing is not null)
        {
            if (!SameSubmission(existing, ownerCorrection))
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

        if (target.Lifecycle == MemoryLifecycle.Superseded || target.SupersededByMemoryId is not null)
        {
            throw new StaleMemoryCorrectionException(target.Id, target.SupersededByMemoryId);
        }

        var superseded = target with
        {
            Lifecycle = MemoryLifecycle.Superseded,
            SupersededByMemoryId = ownerCorrection.Id
        };
        session.Store(superseded);
        session.Store(ownerCorrection);
        session.Store(History(
            $"{ownerCorrection.Id}:owner-correction",
            ownerCorrection,
            null,
            correction.OwnerIdentity.Trim(),
            "OwnerCorrection",
            correction.Reason.Trim(),
            correctedAtUtc));
        session.Store(History(
            $"{ownerCorrection.Id}:superseded:{target.Id}",
            superseded,
            null,
            correction.OwnerIdentity.Trim(),
            "SupersededByOwnerCorrection",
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

    private static bool SameSubmission(AgentMemoryRecord left, AgentMemoryRecord right) =>
        string.Equals(left.SubmissionId, right.SubmissionId, StringComparison.Ordinal)
        && string.Equals(left.Project, right.Project, StringComparison.Ordinal)
        && string.Equals(left.Text, right.Text, StringComparison.Ordinal)
        && string.Equals(left.SubmittedBy, right.SubmittedBy, StringComparison.Ordinal)
        && left.Kind == right.Kind
        && left.Authority == right.Authority
        && Equals(left.Evidence, right.Evidence)
        && string.Equals(left.Uncertainty, right.Uncertainty, StringComparison.Ordinal)
        && string.Equals(left.RelatedMemoryId, right.RelatedMemoryId, StringComparison.Ordinal)
        && left.VerificationOutcome == right.VerificationOutcome
        && left.ValidUntilUtc == right.ValidUntilUtc;

    private async Task<(AgentMemoryRecord Memory, bool Created)> ResolveConcurrentSubmissionAsync(
        AgentMemoryRecord attempted,
        CancellationToken cancellationToken)
    {
        await using var query = store.QuerySession();
        var committed = await query.LoadAsync<AgentMemoryRecord>(attempted.Id, cancellationToken);
        if (committed is not null && SameSubmission(committed, attempted))
        {
            return (committed, false);
        }

        throw new MemorySubmissionConflictException(attempted.SubmissionId);
    }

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

public sealed class MemoryScopeConflictException(string memoryId, string project)
    : Exception($"Memory '{memoryId}' does not belong to exact project scope '{project}'.");

public sealed class StaleMemoryCorrectionException(string memoryId, string? successorMemoryId)
    : Exception($"Memory '{memoryId}' was already superseded by '{successorMemoryId ?? "another memory"}'. Refresh before correcting current memory.");
