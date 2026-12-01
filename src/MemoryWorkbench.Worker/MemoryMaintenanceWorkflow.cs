using System.Diagnostics;
using MemoryWorkbench.Telemetry;
using Dapr.Workflow;
using MemoryWorkbench.Core;
using MemoryWorkbench.Persistence;

namespace MemoryWorkbench.Worker;

public sealed record MemoryMaintenanceWorkflowInput(string MemoryId, string Project, int MaxItems);

public sealed record MemoryMaintenanceWorkflowV2Input(
    string MemoryId,
    string Project,
    int MaxItems,
    string AttemptId);

public sealed record MemoryMaintenanceWorkflowResult(
    MemoryMaintenanceRun Curator,
    MemoryMaintenanceRun Verifier);

public sealed record MemoryMaintenanceActivityInput(
    string RunId,
    string Project,
    MaintenanceRole Role,
    int MaxItems);

public sealed record MemoryMaintenanceActivityV2Input(
    string RunId,
    string Project,
    MaintenanceRole Role,
    int MaxItems,
    string TriggerMemoryId);

public sealed class MemoryMaintenanceWorkflow
    : Workflow<MemoryMaintenanceWorkflowInput, MemoryMaintenanceWorkflowResult>
{
    public const string WorkflowName = nameof(MemoryMaintenanceWorkflow);

    public override async Task<MemoryMaintenanceWorkflowResult> RunAsync(
        WorkflowContext context,
        MemoryMaintenanceWorkflowInput input)
    {
        var curator = await context.CallActivityAsync<MemoryMaintenanceRun>(
            nameof(RunMemoryMaintenanceActivity),
            new MemoryMaintenanceActivityInput(
                $"curator-{input.MemoryId}",
                input.Project,
                MaintenanceRole.Curator,
                input.MaxItems));
        var verifier = await context.CallActivityAsync<MemoryMaintenanceRun>(
            nameof(RunMemoryMaintenanceActivity),
            new MemoryMaintenanceActivityInput(
                $"verifier-{input.MemoryId}",
                input.Project,
                MaintenanceRole.Verifier,
                input.MaxItems));
        return new MemoryMaintenanceWorkflowResult(curator, verifier);
    }
}

public sealed class MemoryMaintenanceWorkflowV2
    : Workflow<MemoryMaintenanceWorkflowV2Input, MemoryMaintenanceWorkflowResult>
{
    public const string WorkflowName = nameof(MemoryMaintenanceWorkflowV2);

    public override async Task<MemoryMaintenanceWorkflowResult> RunAsync(
        WorkflowContext context,
        MemoryMaintenanceWorkflowV2Input input)
    {
        var attemptKey = MemoryMaintenanceAttempt.Key(input.AttemptId);
        var curator = await context.CallActivityAsync<MemoryMaintenanceRun>(
            nameof(RunMemoryMaintenanceV2Activity),
            new MemoryMaintenanceActivityV2Input(
                $"curator-{input.MemoryId}-{attemptKey}",
                input.Project,
                MaintenanceRole.Curator,
                input.MaxItems,
                input.MemoryId));
        var verifier = await context.CallActivityAsync<MemoryMaintenanceRun>(
            nameof(RunMemoryMaintenanceV2Activity),
            new MemoryMaintenanceActivityV2Input(
                $"verifier-{input.MemoryId}-{attemptKey}",
                input.Project,
                MaintenanceRole.Verifier,
                input.MaxItems,
                input.MemoryId));
        return new MemoryMaintenanceWorkflowResult(curator, verifier);
    }
}

public sealed class RunMemoryMaintenanceActivity(MemoryMaintenanceExecutor executor)
    : WorkflowActivity<MemoryMaintenanceActivityInput, MemoryMaintenanceRun>
{
    public override Task<MemoryMaintenanceRun> RunAsync(
        WorkflowActivityContext context,
        MemoryMaintenanceActivityInput input) =>
        executor.RunAsync(
            input.RunId,
            input.Project,
            input.Role,
            input.MaxItems,
            null,
            CancellationToken.None);
}

public sealed class RunMemoryMaintenanceV2Activity(MemoryMaintenanceExecutor executor)
    : WorkflowActivity<MemoryMaintenanceActivityV2Input, MemoryMaintenanceRun>
{
    public override Task<MemoryMaintenanceRun> RunAsync(
        WorkflowActivityContext context,
        MemoryMaintenanceActivityV2Input input) =>
        executor.RunAsync(
            input.RunId,
            input.Project,
            input.Role,
            input.MaxItems,
            input.TriggerMemoryId,
            CancellationToken.None);
}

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
