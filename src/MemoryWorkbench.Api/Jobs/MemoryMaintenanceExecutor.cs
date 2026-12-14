using System.Diagnostics;
using MemoryWorkbench.Telemetry;
using MemoryWorkbench.Core;
using MemoryWorkbench.Persistence;

namespace MemoryWorkbench.Api.Jobs;

public delegate Task<IReadOnlyList<TrustedVerificationExamination>> ExamineRepositoryClaims(
    string scope, IReadOnlyList<AgentMemoryRecord> candidates, CancellationToken cancellationToken);

public sealed class MemoryMaintenanceExecutor(
    AgentMemoryRepository repository,
    MemoryMaintenancePlanner planner,
    IVerificationEvidenceReader evidenceReader,
    WorkbenchMetrics metrics,
    ISemanticCuratorAdvisor? semanticAdvisor = null,
    TimeProvider? timeProvider = null,
    ExamineRepositoryClaims? examineRepositoryClaims = null,
    ProviderSettings? providers = null)
{
    public const int MaximumUnavailableAttemptsPerReport =
        TrustedVerificationPolicy.MaximumUnavailableAttemptsPerReport;

    public async Task<MemoryMaintenanceRun> RunAsync(
        string runId,
        string project,
        MaintenanceRole role,
        int maxItems,
        string? targetReportMemoryId,
        CancellationToken cancellationToken,
        bool verifyScope = false)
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
            var command = new MemoryMaintenanceCommand(
                runId, scope.Key, role, maxItems, startedAtUtc, targetReportMemoryId, verifyScope);
            var advice = SemanticCuratorAdvice.Empty;
            if (role is MaintenanceRole.Curator or MaintenanceRole.TagBackfill)
            {
                if (semanticAdvisor is not null and not NoOpSemanticCuratorAdvisor)
                {
                    var route = new ProviderRoute<ISemanticCuratorAdvisor>(_ => semanticAdvisor, null);
                    (command, advice) = await GetSemanticAdviceAsync(command, route, null, true, cancellationToken);
                }
                else if (semanticAdvisor is null && providers is not null)
                {
                    var (assessment, tags) = await providers.CuratorRoutesAsync(role == MaintenanceRole.TagBackfill, cancellationToken);
                    if (assessment is not null || tags is not null)
                        (command, advice) = await GetSemanticAdviceAsync(command, assessment, tags, false, cancellationToken);
                }
            }
            else if (role == MaintenanceRole.Verifier && verifyScope)
            {
                var examine = examineRepositoryClaims;
                if (examine is null && providers is not null)
                    examine = (await providers.VerifierAsync(cancellationToken)).ExamineAsync;
                if (examine is not null)
                    (command, examinations) = await ExamineScopeAsync(command, examine, cancellationToken);
            }
            else if (role == MaintenanceRole.Verifier)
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

            cancellationToken.ThrowIfCancellationRequested();
            var run = await repository.RunMaintenanceAsync(
                command, planner, examinations, cancellationToken, advice.Assessments, advice.TagProposals);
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

    private async Task<(MemoryMaintenanceCommand Command, IReadOnlyList<TrustedVerificationExamination> Examinations)>
        ExamineScopeAsync(
        MemoryMaintenanceCommand command,
        ExamineRepositoryClaims examine,
        CancellationToken cancellationToken)
    {
        if (command.MaxItems is < 1 or > 1000)
            throw new ArgumentOutOfRangeException(nameof(command));

        var records = await repository.GetForProjectAsync(command.Project, cancellationToken);
        var assessments = await repository.GetVerificationAssessmentsForProjectAsync(command.Project, cancellationToken);
        var eligible = MemoryMaintenancePlanner.ScopeVerificationCandidates(command, records, assessments).ToArray();
        var candidates = eligible.Take(command.MaxItems).ToArray();
        command = command with { VerificationCandidates = candidates, EligibleVerificationItems = eligible.Length };
        if (candidates.Length == 0)
            return (command, []);

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(70), timeProvider ?? TimeProvider.System);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        try
        {
            var results = await examine(command.Project, candidates, linked.Token).WaitAsync(linked.Token);
            return (command, results);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return (command, []);
        }
    }

    internal static async Task<SemanticCuratorAdvice> RunCuratorBatchAsync(
        ProviderRoute<ISemanticCuratorAdvisor> route,
        Func<ISemanticCuratorAdvisor, Task<SemanticCuratorAdvice>> invoke,
        CancellationToken token)
    {
        // A quota failure is still a failed batch if the alternate cannot be started.
        SemanticCuratorAdvice? failure = null;
        return await route.RunAsync(async cli =>
        {
            var result = await invoke(cli);
            if (result.Response == CuratorResponse.ProviderFailure)
                failure = result;
            return result.Response == CuratorResponse.NotAttempted ? failure ?? result : result;
        }, token);
    }

    private async Task<(MemoryMaintenanceCommand, SemanticCuratorAdvice)> GetSemanticAdviceAsync(
        MemoryMaintenanceCommand command,
        ProviderRoute<ISemanticCuratorAdvisor>? advisor,
        ProviderRoute<ISemanticCuratorAdvisor>? tagsAdvisor,
        bool combined,
        CancellationToken cancellationToken)
    {
        if (command.MaxItems is < 1 or > 1000)
            throw new ArgumentOutOfRangeException(nameof(command));

        var records = await repository.GetForProjectAsync(command.Project, cancellationToken);
        var tagCounts = records
            .Where(record => record.Kind is AgentMemoryKind.Observation or AgentMemoryKind.Correction)
            .Where(record => record.Lifecycle is MemoryLifecycle.Active or MemoryLifecycle.Disputed or MemoryLifecycle.Pending)
            .Where(record => record.ValidUntilUtc is null || record.ValidUntilUtc > command.StartedAtUtc)
            .SelectMany(record => record.Tags.Distinct(StringComparer.Ordinal))
            .GroupBy(tag => tag, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);
        var activeRecords = Array.Empty<AgentMemoryRecord>();
        AgentMemoryRecord[] candidates;
        if (command.Role == MaintenanceRole.TagBackfill)
        {
            candidates = MemoryMaintenancePlanner.TagBackfillCandidates(command, records)
                .Take(command.MaxItems)
                .ToArray();
        }
        else
        {
            activeRecords = records
                .Where(record => record.Lifecycle is MemoryLifecycle.Active or MemoryLifecycle.Disputed)
                .Where(record => record.Kind is AgentMemoryKind.Observation or AgentMemoryKind.Correction)
                .ToArray();
            var activeObservationTexts = activeRecords
                .Where(record => record.Kind == AgentMemoryKind.Observation)
                .Select(record => AgentMemoryFactory.CanonicalText(record.Text))
                .ToHashSet(StringComparer.Ordinal);
            candidates = MemoryMaintenancePlanner.CuratorCandidates(command, records)
                .Take(command.MaxItems)
                .Where(record => record.Lifecycle == MemoryLifecycle.Pending
                    && record.Kind == AgentMemoryKind.Observation
                    && record.Authority != MemoryAuthority.OwnerCorrection
                    && (record.ValidUntilUtc is null || record.ValidUntilUtc > command.StartedAtUtc)
                    && (activeRecords.Length > 0 || record.Tags.Length == 0))
                .Where(record => !activeObservationTexts.Contains(AgentMemoryFactory.CanonicalText(record.Text)))
                .Take(SemanticCuratorProtocol.MaximumPendingPerPrompt)
                .ToArray();
        }

        var assessments = new List<SemanticCuratorAssessment>();
        var proposals = new List<SemanticCuratorTagProposal>();
        var stats = new BackfillDiagnostics();
        // Leave time in the durable worker's 90-second attempt for persistence and verification.
        // A slow sequence of prompts must not discard completed batches on every queue retry.
        using var adviceDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(60), timeProvider ?? TimeProvider.System);
        using var adviceCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, adviceDeadline.Token);
        foreach (var batch in candidates.Chunk(SemanticCuratorProtocol.MaximumPendingPerPrompt))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (adviceDeadline.IsCancellationRequested)
            {
                stats = stats with { DeadlineReached = true };
                break;
            }

            stats = stats with { AttemptedBatches = stats.AttemptedBatches + 1 };
            SemanticCuratorAdvice advice;
            try
            {
                var vocabulary = SemanticCuratorProtocol.SelectScopeVocabulary(
                    tagCounts.Select(item => new SemanticCuratorTagFrequency(item.Key, item.Value))).ToArray();
                if (command.Role == MaintenanceRole.TagBackfill || combined)
                    advice = await RunCuratorBatchAsync(combined ? advisor! : tagsAdvisor!, cli => cli.AdviseAsync(
                        command.Project, command.Role, batch, activeRecords, vocabulary, adviceCancellation.Token), adviceCancellation.Token);
                else
                {
                    async Task<SemanticCuratorAdvice> RunPartAsync(ProviderRoute<ISemanticCuratorAdvisor>? route, bool tags)
                    {
                        if (route is null || !tags && activeRecords.Length == 0)
                            return SemanticCuratorAdvice.Empty;
                        var inputs = tags ? batch.Where(item => item.Tags.Length == 0).ToArray() : batch;
                        if (inputs.Length == 0)
                            return SemanticCuratorAdvice.Empty;
                        try
                        {
                            var result = await RunCuratorBatchAsync(route, cli => cli.AdviseAsync(
                                command.Project, command.Role, inputs, tags ? [] : activeRecords,
                                tags ? vocabulary : [], adviceCancellation.Token), adviceCancellation.Token);
                            return result.Response == CuratorResponse.Success ? result : SemanticCuratorAdvice.Empty;
                        }
                        catch
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            return SemanticCuratorAdvice.Empty;
                        }
                    }

                    // Both share the deadline. A stale route, timeout or malformed response only loses its own output.
                    var assessment = RunPartAsync(advisor, false);
                    var tagging = RunPartAsync(tagsAdvisor, true);
                    await Task.WhenAll(assessment, tagging);
                    advice = new((await assessment).Assessments, (await tagging).TagProposals);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException) when (adviceDeadline.IsCancellationRequested)
            {
                stats = stats with { DeadlineReached = true };
                break;
            }
            catch
            {
                advice = SemanticCuratorAdvice.Empty with { Response = CuratorResponse.ProviderFailure };
            }

            var received = advice.ReceivedProposals ?? advice.TagProposals.Count;
            stats = advice.Response switch
            {
                CuratorResponse.NotAttempted => stats with { AttemptedBatches = stats.AttemptedBatches - 1 },
                CuratorResponse.ProviderFailure => stats with { ProviderFailures = stats.ProviderFailures + 1 },
                CuratorResponse.InvalidOutput => stats with { InvalidOutputs = stats.InvalidOutputs + 1 },
                _ when received == 0 => stats with { EmptyResponses = stats.EmptyResponses + 1 },
                _ => stats with { ReceivedProposals = stats.ReceivedProposals + received }
            };
            if (advice.Response != CuratorResponse.Success)
            {
                continue;
            }

            var candidateIds = batch.Select(record => record.Id).ToHashSet(StringComparer.Ordinal);
            if (command.Role == MaintenanceRole.Curator)
            {
                assessments.AddRange(advice.Assessments.Where(item => candidateIds.Contains(item.PendingMemoryId)));
                proposals.AddRange(advice.TagProposals.Where(item => candidateIds.Contains(item.MemoryId)));
                continue;
            }

            foreach (var proposal in advice.TagProposals)
            {
                // The planner uses the first proposal for each selected record.
                if (string.IsNullOrWhiteSpace(proposal.MemoryId) || !candidateIds.Remove(proposal.MemoryId)
                    || proposal.Tags is null || string.IsNullOrWhiteSpace(proposal.AdvisorIdentity)
                    || string.IsNullOrWhiteSpace(proposal.Rationale))
                    continue;

                var tags = MemoryTags.NormalizeProposals(proposal.Tags);
                if (tags.Length == 0)
                    continue;

                proposals.Add(proposal with { Tags = tags });
                foreach (var tag in tags)
                    tagCounts[tag] = tagCounts.GetValueOrDefault(tag) + 1;
            }
        }

        if (command.Role == MaintenanceRole.TagBackfill)
            command = command with { Backfill = stats with { UsableProposals = proposals.Count } };
        return (command, new(assessments, proposals));
    }
}
