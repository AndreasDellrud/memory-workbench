using MemoryWorkbench.Persistence;

namespace MemoryWorkbench.Worker;

public sealed record AcceptedWorkRecoveryCommand(string Project, int MaxItems = 100, long AfterGeneration = 0, long? CutoffGeneration = null);
public sealed record AcceptedWorkRecoveryResult(
    long CutoffGeneration, long EndGeneration, long? NextAfterGeneration,
    int Scanned, int Remaining, int Applied, int Queued, int Obsolete, int Conflicts,
    string LegacyCoverage, IReadOnlyList<string> IncompleteReasons);

public sealed class AcceptedWorkRecovery(
    AcceptedWorkRepository requests, IAcceptedWorkWorkflowGateway gateway)
{
    public async Task<AcceptedWorkRecoveryResult> RecoverAsync(AcceptedWorkRecoveryCommand command, CancellationToken cancellationToken)
    {
        var batch = await requests.ReadBatchAsync(command.Project, command.MaxItems, command.AfterGeneration,
            command.CutoffGeneration, cancellationToken);
        var selected = batch.Reviews.Select(request => (request.Generation, Review: (AcceptedReviewRequest?)request, Maintenance: (AcceptedMaintenanceRequest?)null))
            .Concat(batch.Maintenance.Select(request => (request.Generation, Review: (AcceptedReviewRequest?)null, Maintenance: (AcceptedMaintenanceRequest?)request)))
            .OrderBy(request => request.Generation).Take(command.MaxItems).ToArray();
        var applied = 0;
        var queued = 0;
        var obsolete = 0;
        var conflicts = 0;
        var reasons = new HashSet<string>(StringComparer.Ordinal) { "LegacyCoverageNotEstablished" };
        foreach (var item in selected)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                if (item.Review is { } review)
                {
                    var current = await requests.ReconcileReviewAsync(review.ArchiveId, review.CandidateId, cancellationToken);
                    if (current?.State == AcceptedWorkState.Applied) { applied++; continue; }
                    if (current?.State == AcceptedWorkState.Obsolete) { obsolete++; continue; }
                    if (current?.State == AcceptedWorkState.Conflict) { conflicts++; reasons.Add("ConflictingEffect"); continue; }
                    if (review.WorkflowVersion is not 1 and not 2 || review.Decision is null || review.Reviewer is null)
                        throw new UnsupportedAcceptedWorkException(review.Id);
                    await gateway.DispatchReviewAsync(current ?? review, cancellationToken);
                    current = await requests.ReconcileReviewAsync(review.ArchiveId, review.CandidateId, cancellationToken);
                    if (current?.State == AcceptedWorkState.Applied) applied++;
                    else if (current?.State == AcceptedWorkState.Obsolete) obsolete++;
                    else queued++;
                }
                else if (item.Maintenance is { } maintenance)
                {
                    var current = await requests.ReconcileMaintenanceAsync(maintenance.Id, cancellationToken);
                    if (current?.State == AcceptedWorkState.Applied) { applied++; continue; }
                    if (current?.State == AcceptedWorkState.Conflict) { conflicts++; reasons.Add("ConflictingEffect"); continue; }
                    if (maintenance.WorkflowVersion != 2) throw new UnsupportedAcceptedWorkException(maintenance.Id);
                    await gateway.DispatchMaintenanceAsync(current ?? maintenance, cancellationToken);
                    current = await requests.ReconcileMaintenanceAsync(maintenance.Id, cancellationToken);
                    if (current?.State == AcceptedWorkState.Applied) applied++;
                    else queued++;
                }
            }
            catch (SourcePreviouslyDeletedException)
            {
                if (item.Review is { } review)
                    await requests.ReconcileReviewAsync(review.ArchiveId, review.CandidateId, cancellationToken);
                obsolete++;
            }
            catch (AcceptedWorkRuntimeConflictException) { conflicts++; reasons.Add("RuntimePayloadOrEffectNotEstablished"); }
            catch (UnsupportedAcceptedWorkException) { reasons.Add("UnsupportedWorkflowVersion"); }
            catch (CandidateNotFoundException) { reasons.Add("MissingTarget"); }
            catch (MemoryNotFoundException) { reasons.Add("MissingTarget"); }
            catch (AcceptedWorkConflictException) { conflicts++; reasons.Add("ConflictingRequest"); }
            catch (ReviewConflictException) { conflicts++; reasons.Add("ConflictingEffect"); }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception) { reasons.Add("RuntimeUnavailableOrDispatchUncertain"); }
        }
        var cursor = selected.Length == 0 ? command.AfterGeneration : selected[^1].Generation;
        var counts = await requests.CountAsync(command.Project, batch.CutoffGeneration, cursor, cancellationToken);
        if (counts.Generation != batch.CutoffGeneration) reasons.Add("ConcurrentIngress");
        if (counts.Conflicts > 0) reasons.Add("ConflictingEffect");
        if (counts.Pending > 0) reasons.Add("PendingApplication");
        return new AcceptedWorkRecoveryResult(batch.CutoffGeneration, counts.Generation,
            counts.BeyondCursor > 0 ? cursor : null, selected.Length, counts.Pending,
            applied, queued, obsolete, Math.Max(conflicts, counts.Conflicts), "NotEstablished", reasons.Order(StringComparer.Ordinal).ToArray());
    }
}
