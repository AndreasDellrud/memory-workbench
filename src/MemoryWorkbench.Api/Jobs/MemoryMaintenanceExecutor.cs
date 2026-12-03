using System.Diagnostics;
using MemoryWorkbench.Telemetry;
using MemoryWorkbench.Core;
using MemoryWorkbench.Persistence;

namespace MemoryWorkbench.Api.Jobs;

public sealed class MemoryMaintenanceExecutor(
    AgentMemoryRepository repository,
    MemoryMaintenancePlanner planner,
    IVerificationEvidenceReader evidenceReader,
    WorkbenchMetrics metrics)
{
    public const int MaximumUnavailableAttemptsPerReport =
        TrustedVerificationPolicy.MaximumUnavailableAttemptsPerReport;

    public async Task<MemoryMaintenanceRun> RunAsync(
        string runId,
        string project,
        MaintenanceRole role,
        int maxItems,
        string? targetReportMemoryId,
        CancellationToken cancellationToken)
    {
        var started = Stopwatch.GetTimestamp();
        var outcome = MaintenanceOutcome.Failed;
        try
        {
            var scope = MemoryScope.Parse(project);
            var completedRun = await repository.GetMaintenanceRunAsync(runId, cancellationToken);
            if (completedRun is not null)
            {
                outcome = MaintenanceOutcome.Reused;
                return completedRun;
            }

            var startedAtUtc = DateTimeOffset.UtcNow;
            IReadOnlyList<TrustedVerificationExamination> examinations = [];
            if (role == MaintenanceRole.Verifier)
            {
                var records = await repository.GetForProjectAsync(scope.Key, cancellationToken);
                var assessments = await repository.GetVerificationAssessmentsForProjectAsync(scope.Key, cancellationToken);
                var byId = records.ToDictionary(record => record.Id, StringComparer.Ordinal);
                var reports = records
                    .Where(record => record.Kind == AgentMemoryKind.VerificationEvidence)
                    .Where(record => record.Lifecycle == MemoryLifecycle.Active)
                    .Where(record => record.LastVerifierRunId is null
                        || record.Verification == MemoryVerification.Unverified
                            && string.Equals(record.Id, targetReportMemoryId, StringComparison.Ordinal))
                    .OrderBy(record => record.SubmittedAtUtc)
                    .ThenBy(record => record.Id, StringComparer.Ordinal)
                    .Take(maxItems)
                    .ToArray();
                var examined = new List<TrustedVerificationExamination>(reports.Length);
                foreach (var report in reports)
                {
                    byId.TryGetValue(report.RelatedMemoryId ?? string.Empty, out var target);
                    var unavailableAttempts = assessments.Count(assessment =>
                        string.Equals(assessment.ReportMemoryId, report.Id, StringComparison.Ordinal)
                        && assessment.Status == VerificationExaminationStatus.Unavailable);
                    if (unavailableAttempts >= MaximumUnavailableAttemptsPerReport)
                    {
                        var prior = assessments.Last(assessment =>
                            string.Equals(assessment.ReportMemoryId, report.Id, StringComparison.Ordinal));
                        examined.Add(new TrustedVerificationExamination
                        {
                            ReportMemoryId = report.Id,
                            TargetMemoryId = report.RelatedMemoryId ?? string.Empty,
                            Status = VerificationExaminationStatus.Rejected,
                            Outcome = null,
                            VerifierIdentity = prior.VerifierIdentity,
                            Evidence = report.Evidence,
                            ArtifactSha256 = prior.ArtifactSha256,
                            TargetContentSha256 = target is null
                                ? string.Empty
                                : TrustedVerificationIdentity.ClaimContentSha256(target.Text),
                            VerifierPolicyVersion = TrustedVerificationPolicy.BoundedUnavailablePolicyVersion,
                            ExaminedAtUtc = startedAtUtc,
                            Explanation = $"The report reached the bounded limit of {MaximumUnavailableAttemptsPerReport} unavailable evidence attempts."
                        });
                        continue;
                    }

                    examined.Add(await evidenceReader.ExamineAsync(
                        report,
                        target,
                        startedAtUtc,
                        cancellationToken));
                }

                examinations = examined;
            }

            var run = await repository.RunMaintenanceAsync(
                new MemoryMaintenanceCommand(
                    runId,
                    scope.Key,
                    role,
                    maxItems,
                    startedAtUtc,
                    targetReportMemoryId),
                planner,
                examinations,
                cancellationToken);
            outcome = MaintenanceOutcome.Returned;
            return run;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            outcome = MaintenanceOutcome.Cancelled;
            throw;
        }
        finally
        {
            metrics.RecordMaintenance(role switch
            {
                MaintenanceRole.Curator => MaintenanceMetricRole.Curator,
                MaintenanceRole.Verifier => MaintenanceMetricRole.Verifier,
                _ => MaintenanceMetricRole.Other
            }, outcome, started);
        }
    }
}
