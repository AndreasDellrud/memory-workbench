namespace MemoryWorkbench.Core;

public enum MaintenanceRole
{
    Curator,
    Verifier,
    TagBackfill
}

public sealed record MemoryMaintenanceCommand(
    string RunId,
    string Project,
    MaintenanceRole Role,
    int MaxItems,
    DateTimeOffset StartedAtUtc,
    string? TargetReportMemoryId = null,
    bool VerifyScope = false)
{
    public BackfillDiagnostics? Backfill { get; init; }
    public DateTimeOffset? AppliedAtUtc { get; init; }
    public IReadOnlyList<AgentMemoryRecord> VerificationCandidates { get; init; } = [];
    public int? EligibleVerificationItems { get; init; }
}

public sealed record MemoryRecordTransition(
    AgentMemoryRecord Before,
    AgentMemoryRecord After,
    string Reason,
    string? TagAdvisorIdentity = null);

public sealed record MemoryMaintenancePlan(
    MemoryMaintenanceRun Run,
    IReadOnlyList<MemoryRecordTransition> Transitions,
    IReadOnlyList<MemoryVerificationAssessment> Assessments);

public sealed record BackfillDiagnostics
{
    public int AttemptedBatches { get; init; }
    public int ProviderFailures { get; init; }
    public int InvalidOutputs { get; init; }
    public int EmptyResponses { get; init; }
    public int ReceivedProposals { get; init; }
    public int UsableProposals { get; init; }
    public bool DeadlineReached { get; init; }
    public string? Reason { get; init; }

    internal string? Explain(int eligible, int changed)
    {
        var reasons = new List<string>();
        if (eligible == 0)
            reasons.Add("No eligible observations remain.");
        else if (AttemptedBatches == 0)
            reasons.Add("No curator attempt.");
        if (ProviderFailures > 0)
            reasons.Add("Curator provider failed.");
        if (InvalidOutputs > 0)
            reasons.Add("Missing or invalid curator output.");
        if (EmptyResponses > 0)
            reasons.Add("Curator returned empty advice.");
        if (ReceivedProposals > UsableProposals)
            reasons.Add("Proposals were rejected.");
        if (UsableProposals > changed)
            reasons.Add("Usable proposals were not applied.");
        if (DeadlineReached)
            reasons.Add("Curator time limit reached.");
        return reasons.Count == 0 ? null : string.Join(" ", reasons);
    }
}

public sealed record MemoryMaintenanceRun
{
    public BackfillDiagnostics? Backfill { get; init; }
    public required string Id { get; init; }
    public required string Project { get; init; }
    public MemoryScopeKind ScopeKind => MemoryScope.Classify(Project);
    public required MaintenanceRole Role { get; init; }
    public required int MaxItems { get; init; }
    public required int EligibleItems { get; init; }
    public required int ExaminedItems { get; init; }
    public required int ChangedItems { get; init; }
    public required int DuplicateItems { get; init; }
    public required int ExcludedItems { get; init; }
    public required int StaleItems { get; init; }
    public required int SupportedItems { get; init; }
    public required int RefutedItems { get; init; }
    public required int ContestedItems { get; init; }
    public required int UnsupportedItems { get; init; }
    public required int UnavailableEvidenceItems { get; init; }
    public required bool BudgetExhausted { get; init; }
    public required DateTimeOffset StartedAtUtc { get; init; }
    public required DateTimeOffset CompletedAtUtc { get; init; }
}

public sealed class MemoryMaintenancePlanner
{
    public MemoryMaintenancePlan Plan(
        MemoryMaintenanceCommand command,
        IReadOnlyList<AgentMemoryRecord> records,
        IReadOnlyList<TrustedVerificationExamination>? examinations = null,
        IReadOnlyList<MemoryVerificationAssessment>? existingAssessments = null,
        IReadOnlyList<SemanticCuratorAssessment>? semanticAssessments = null,
        IReadOnlyList<SemanticCuratorTagProposal>? tagProposals = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(command.RunId);
        var scope = MemoryScope.Parse(command.Project);
        if (!string.Equals(command.Project, scope.Key, StringComparison.Ordinal))
        {
            command = command with { Project = scope.Key };
        }
        if (command.MaxItems is < 1 or > 1000)
        {
            throw new ArgumentOutOfRangeException(nameof(command), "Maintenance max items must be between 1 and 1000.");
        }

        if (command.VerifyScope && command.Role != MaintenanceRole.Verifier)
            throw new ArgumentException("Only Verifier maintenance can verify a repository scope.", nameof(command));

        return command.Role switch
        {
            MaintenanceRole.Curator when examinations is { Count: > 0 } =>
                throw new ArgumentException("Curator maintenance cannot apply verifier examinations.", nameof(examinations)),
            MaintenanceRole.Curator => PlanCurator(command, records, semanticAssessments ?? [], tagProposals ?? [], cancellationToken),
            MaintenanceRole.TagBackfill when examinations is { Count: > 0 }
                || semanticAssessments is { Count: > 0 } =>
                throw new ArgumentException("Tag backfill can only apply tag proposals."),
            MaintenanceRole.TagBackfill => PlanTagBackfill(command, records, tagProposals ?? []),
            MaintenanceRole.Verifier when tagProposals is { Count: > 0 } =>
                throw new ArgumentException("Verifier maintenance cannot apply tag proposals.", nameof(tagProposals)),
            MaintenanceRole.Verifier when semanticAssessments is { Count: > 0 } =>
                throw new ArgumentException("Verifier maintenance cannot apply semantic curator assessments.", nameof(semanticAssessments)),
            MaintenanceRole.Verifier => PlanVerifier(
                command,
                records,
                examinations ?? [],
                existingAssessments ?? []),
            _ => throw new ArgumentOutOfRangeException(nameof(command))
        };
    }

    private static MemoryMaintenancePlan PlanCurator(
        MemoryMaintenanceCommand command,
        IReadOnlyList<AgentMemoryRecord> records,
        IReadOnlyList<SemanticCuratorAssessment> semanticAssessments,
        IReadOnlyList<SemanticCuratorTagProposal> tagProposals, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var working = records.ToDictionary(record => record.Id, StringComparer.Ordinal);
        var semanticByPendingId = semanticAssessments
            .GroupBy(assessment => assessment.PendingMemoryId, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
        var ownerFacts = new OwnerFactIndex(records.Where(record => record.Project == command.Project),
            includeReplays: true, pendingAdvice: semanticByPendingId, cancellationToken: cancellationToken);
        static bool Compatible(AgentMemoryRecord incoming, AgentMemoryRecord retained) =>
            incoming.FactKey == retained.FactKey && incoming.RelatedMemoryId == retained.RelatedMemoryId;

        var proposalsById = IndexTagProposals(tagProposals);
        var eligible = CuratorCandidates(command, records).ToArray();
        var transitions = new List<MemoryRecordTransition>();

        foreach (var record in eligible.Take(command.MaxItems))
        {
            AgentMemoryRecord updated;
            string reason;

            if (record.Kind == AgentMemoryKind.Conversation)
            {
                updated = record with
                {
                    Lifecycle = MemoryLifecycle.Excluded,
                    Verification = MemoryVerification.NotApplicable,
                    LastCuratorRunId = command.RunId
                };
                reason = "Conversational content remains inspectable but cannot become knowledge, an instruction, or a preference.";
            }
            else if (record.ValidUntilUtc is { } validUntil && validUntil <= command.StartedAtUtc)
            {
                updated = record with
                {
                    Lifecycle = MemoryLifecycle.Stale,
                    LastCuratorRunId = command.RunId
                };
                reason = "The submitting agent's explicit validity window has elapsed.";
            }
            else if (ownerFacts.Blocks(record)
                || semanticByPendingId.TryGetValue(record.Id, out var advice)
                    && advice.Relation != SemanticCuratorRelation.Distinct
                    && advice.TargetMemoryId is { } advisedId
                    && working.TryGetValue(advisedId, out var advised)
                    && advised.Project == command.Project
                    && (ownerFacts.Blocks(advised) || ownerFacts.IsProtected(advisedId)
                        && (record.Kind != AgentMemoryKind.Observation
                            || advised.Lifecycle is not (MemoryLifecycle.Active or MemoryLifecycle.Disputed))))
            {
                updated = record with
                {
                    Lifecycle = MemoryLifecycle.Disputed,
                    RelatedMemoryId = record.RelatedMemoryId is not null || ownerFacts.Blocks(record) ? record.RelatedMemoryId
                        : semanticByPendingId[record.Id].TargetMemoryId,
                    LastCuratorRunId = command.RunId
                };
                reason = "Agent evidence cannot supersede an owner correction or reopen a protected fact.";
            }
            else if (record.Kind == AgentMemoryKind.Correction)
            {
                (updated, reason) = CurateCorrection(record, command, working, transitions);
            }
            else
            {
                var duplicate = ownerFacts.IsProtected(record.Id) ? null : working.Values
                    .Where(candidate => candidate.Id != record.Id)
                    .Where(candidate => string.Equals(candidate.Project, record.Project, StringComparison.Ordinal))
                    .Where(candidate => candidate.Kind == record.Kind)
                    .Where(candidate => candidate.Lifecycle is MemoryLifecycle.Active or MemoryLifecycle.Disputed)
                    .FirstOrDefault(candidate => Compatible(record, candidate)
                        && IsDuplicate(record, candidate) && !ownerFacts.Blocks(candidate));

                if (duplicate is not null)
                {
                    updated = record with
                    {
                        Lifecycle = MemoryLifecycle.Duplicate,
                        DuplicateOfMemoryId = duplicate.Id,
                        LastCuratorRunId = command.RunId
                    };
                    reason = $"Exact normalized content duplicates retained memory '{duplicate.Id}'.";
                }
                else if (record.Kind == AgentMemoryKind.Observation
                    && semanticByPendingId.TryGetValue(record.Id, out var semantic)
                    && (semantic.Relation != SemanticCuratorRelation.SemanticDuplicate
                        || semantic.TargetMemoryId is { } id && working.TryGetValue(id, out var retained)
                            && (retained.Authority == MemoryAuthority.OwnerCorrection || Compatible(record, retained)))
                    && TryCurateSemanticObservation(record, semantic, command, working, transitions, out var semanticUpdated, out var semanticReason))
                {
                    updated = semanticUpdated;
                    reason = semanticReason;
                }
                else
                {
                    updated = record with
                    {
                        Lifecycle = MemoryLifecycle.Active,
                        LastCuratorRunId = command.RunId
                    };
                    reason = "Retained with its submitted authority and uncertainty; retention is not verification.";
                }
            }

            // The advice map lasts only for this batch. Persist the decision
            // independently of both submitted links and duplicate lineage.
            if (record.Lifecycle == MemoryLifecycle.Pending && ownerFacts.IsProtected(record.Id)
                && record.Authority != MemoryAuthority.OwnerCorrection)
            {
                updated = updated with { IsProtectedReplay = true };
                // Stale advice can arrive after the target was superseded or
                // withdrawn. Preserve exact duplicate identity across retries.
                if (record.Kind == AgentMemoryKind.Observation
                    && semanticByPendingId.TryGetValue(record.Id, out var duplicateAdvice)
                    && duplicateAdvice.Relation == SemanticCuratorRelation.SemanticDuplicate
                    && duplicateAdvice.TargetMemoryId is { } duplicateId && duplicateId != record.Id
                    && ownerFacts.IsProtected(duplicateId))
                    updated = updated with
                    {
                        DuplicateOfMemoryId = duplicateId,
                        RelatedMemoryId = updated.Lifecycle == MemoryLifecycle.Disputed
                            ? updated.RelatedMemoryId ?? duplicateId : updated.RelatedMemoryId
                    };
            }

            var transition = new MemoryRecordTransition(record, updated, reason);
            if (record.Lifecycle == MemoryLifecycle.Pending && CanReceiveTags(record)
                && updated.Lifecycle is MemoryLifecycle.Active or MemoryLifecycle.Disputed
                && proposalsById.TryGetValue(record.Id, out var proposal))
            {
                transition = AddProposedTags(transition, proposal);
            }

            working[record.Id] = transition.After;
            transitions.Add(transition);
        }

        return BuildPlan(command, eligible.Length, transitions, []);
    }

    public static IEnumerable<AgentMemoryRecord> CuratorCandidates(
        MemoryMaintenanceCommand command, IEnumerable<AgentMemoryRecord> records) =>
        records
            .Where(record => string.Equals(record.Project, command.Project, StringComparison.Ordinal))
            .Where(record => record.Lifecycle == MemoryLifecycle.Pending
                || record.Lifecycle is MemoryLifecycle.Active or MemoryLifecycle.Disputed
                    && record.ValidUntilUtc is { } validUntil
                    && validUntil <= command.StartedAtUtc)
            .OrderBy(record => record.SubmittedAtUtc)
            .ThenBy(record => record.Id, StringComparer.Ordinal);

    public static IEnumerable<AgentMemoryRecord> TagBackfillCandidates(
        MemoryMaintenanceCommand command, IEnumerable<AgentMemoryRecord> records) =>
        records
            .Where(record => string.Equals(record.Project, command.Project, StringComparison.Ordinal))
            .Where(record => record.ValidUntilUtc is null || record.ValidUntilUtc > command.StartedAtUtc)
            .Where(record => record.Lifecycle is MemoryLifecycle.Active or MemoryLifecycle.Disputed)
            .Where(CanReceiveTags)
            .OrderBy(record => record.SubmittedAtUtc)
            .ThenBy(record => record.Id, StringComparer.Ordinal);

    internal static bool CanReceiveTags(AgentMemoryRecord record) =>
        record.Kind == AgentMemoryKind.Observation
        && record.Authority != MemoryAuthority.OwnerCorrection
        && record.Tags.Length == 0;

    private static MemoryMaintenancePlan PlanTagBackfill(
        MemoryMaintenanceCommand command,
        IReadOnlyList<AgentMemoryRecord> records,
        IReadOnlyList<SemanticCuratorTagProposal> tagProposals)
    {
        var proposalsById = IndexTagProposals(tagProposals);
        var eligible = TagBackfillCandidates(command, records).ToArray();
        var transitions = new List<MemoryRecordTransition>();
        foreach (var record in eligible.Take(command.MaxItems))
        {
            if (!proposalsById.TryGetValue(record.Id, out var proposal))
                continue;

            var transition = AddProposedTags(new(record, record, string.Empty), proposal);
            if (transition.TagAdvisorIdentity is not null)
                transitions.Add(transition);
        }

        var diagnostics = command.Backfill ?? new BackfillDiagnostics
        {
            ReceivedProposals = tagProposals.Count,
            UsableProposals = tagProposals.Count
        };
        var plan = BuildPlan(command, eligible.Length, transitions, []);
        var summary = diagnostics with { Reason = diagnostics.Explain(eligible.Length, transitions.Count) };
        return plan with { Run = plan.Run with { Backfill = summary } };
    }

    private static Dictionary<string, SemanticCuratorTagProposal> IndexTagProposals(
        IReadOnlyList<SemanticCuratorTagProposal> proposals) =>
        proposals.Where(proposal => !string.IsNullOrWhiteSpace(proposal.MemoryId))
            .GroupBy(proposal => proposal.MemoryId, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);

    private static MemoryRecordTransition AddProposedTags(
        MemoryRecordTransition transition, SemanticCuratorTagProposal proposal)
    {
        if (proposal.Tags is null || string.IsNullOrWhiteSpace(proposal.AdvisorIdentity)
            || string.IsNullOrWhiteSpace(proposal.Rationale))
            return transition;

        var tags = MemoryTags.NormalizeProposals(proposal.Tags);
        if (tags.Length == 0)
            return transition;

        var rationale = proposal.Rationale.Trim();
        rationale = rationale[..Math.Min(rationale.Length, SemanticCuratorProtocol.MaximumRationaleChars)];
        var tagReason = $"Tags added by {proposal.AdvisorIdentity}: {rationale}";
        return transition with
        {
            After = transition.After with { Tags = tags },
            Reason = string.IsNullOrEmpty(transition.Reason) ? tagReason : $"{transition.Reason} {tagReason}",
            TagAdvisorIdentity = proposal.AdvisorIdentity
        };
    }

    private static bool TryCurateSemanticObservation(
        AgentMemoryRecord record,
        SemanticCuratorAssessment assessment,
        MemoryMaintenanceCommand command,
        IDictionary<string, AgentMemoryRecord> working,
        ICollection<MemoryRecordTransition> transitions,
        out AgentMemoryRecord updated,
        out string reason)
    {
        updated = record;
        reason = string.Empty;

        if (assessment.Relation == SemanticCuratorRelation.Distinct
            || string.IsNullOrWhiteSpace(assessment.TargetMemoryId)
            || string.Equals(assessment.TargetMemoryId, record.Id, StringComparison.Ordinal)
            || !working.TryGetValue(assessment.TargetMemoryId, out var target)
            || !string.Equals(target.Project, record.Project, StringComparison.Ordinal)
            || target.Lifecycle is not (MemoryLifecycle.Active or MemoryLifecycle.Disputed)
            || target.Kind is not (AgentMemoryKind.Observation or AgentMemoryKind.Correction))
        {
            return false;
        }

        if (record.RelatedMemoryId is { } submitted && submitted != target.Id)
        {
            updated = record with
            {
                Lifecycle = MemoryLifecycle.Disputed,
                LastCuratorRunId = command.RunId
            };
            reason = "Semantic advice conflicts with the submitted relationship.";
            return true;
        }

        var detail = string.IsNullOrWhiteSpace(assessment.Rationale)
            ? $"Classified by {assessment.AdvisorIdentity}."
            : $"{assessment.Rationale} ({assessment.AdvisorIdentity})";

        switch (assessment.Relation)
        {
            case SemanticCuratorRelation.SemanticDuplicate:
                updated = record with
                {
                    Lifecycle = MemoryLifecycle.Duplicate,
                    DuplicateOfMemoryId = target.Id,
                    LastCuratorRunId = command.RunId
                };
                reason = $"Semantic duplicate of retained memory '{target.Id}': {detail}";
                return true;

            case SemanticCuratorRelation.Contradicts:
                if (target.Authority != MemoryAuthority.OwnerCorrection && target.Lifecycle == MemoryLifecycle.Active)
                {
                    var disputedTarget = target with
                    {
                        Lifecycle = MemoryLifecycle.Disputed,
                        LastCuratorRunId = command.RunId
                    };
                    working[target.Id] = disputedTarget;
                    transitions.Add(new MemoryRecordTransition(
                        target,
                        disputedTarget,
                        $"Marked disputed due to contradiction with observation '{record.Id}': {detail}"));
                }

                updated = record with
                {
                    Lifecycle = MemoryLifecycle.Disputed,
                    RelatedMemoryId = target.Id,
                    LastCuratorRunId = command.RunId
                };
                reason = target.Authority == MemoryAuthority.OwnerCorrection
                    ? $"Contradicts owner correction '{target.Id}'; owner correction remains active while this observation is disputed: {detail}"
                    : $"Contradicts retained memory '{target.Id}'; both claims remain inspectable as disputed: {detail}";
                return true;

            case SemanticCuratorRelation.Supersedes:
                if (target.Authority == MemoryAuthority.OwnerCorrection)
                {
                    updated = record with
                    {
                        Lifecycle = MemoryLifecycle.Disputed,
                        RelatedMemoryId = target.Id,
                        LastCuratorRunId = command.RunId
                    };
                    reason = $"Semantic curator cannot supersede owner correction '{target.Id}'; retained as disputed: {detail}";
                    return true;
                }

                if (target.Verification == MemoryVerification.Supported && record.Verification != MemoryVerification.Supported)
                {
                    updated = record with
                    {
                        Lifecycle = MemoryLifecycle.Disputed,
                        RelatedMemoryId = target.Id,
                        LastCuratorRunId = command.RunId
                    };
                    reason = $"Unverified observation cannot supersede verified memory '{target.Id}'; retained as disputed: {detail}";
                    return true;
                }

                var supersededTarget = target with
                {
                    Lifecycle = MemoryLifecycle.Superseded,
                    SupersededByMemoryId = record.Id,
                    LastCuratorRunId = command.RunId
                };
                working[target.Id] = supersededTarget;
                transitions.Add(new MemoryRecordTransition(
                    target,
                    supersededTarget,
                    $"Superseded by newer observation '{record.Id}': {detail}"));

                updated = record with
                {
                    Lifecycle = MemoryLifecycle.Active,
                    RelatedMemoryId = target.Id,
                    LastCuratorRunId = command.RunId
                };
                reason = $"Supersedes older unverified memory '{target.Id}' while remaining unverified: {detail}";
                return true;

            default:
                return false;
        }
    }

    private static (AgentMemoryRecord Updated, string Reason) CurateCorrection(
        AgentMemoryRecord correction,
        MemoryMaintenanceCommand command,
        IDictionary<string, AgentMemoryRecord> working,
        ICollection<MemoryRecordTransition> transitions)
    {
        if (correction.RelatedMemoryId is null
            || !working.TryGetValue(correction.RelatedMemoryId, out var target)
            || !string.Equals(target.Project, correction.Project, StringComparison.Ordinal))
        {
            return (correction with
            {
                Lifecycle = MemoryLifecycle.Disputed,
                LastCuratorRunId = command.RunId
            }, "The correction target does not exist in this exact scope; the correction cannot silently replace another record.");
        }

        if (target.Authority == MemoryAuthority.OwnerCorrection)
        {
            return (correction with
            {
                Lifecycle = MemoryLifecycle.Disputed,
                LastCuratorRunId = command.RunId
            }, "Agent maintenance cannot supersede an owner correction.");
        }

        if (target.Kind == AgentMemoryKind.Observation && target.Lifecycle == MemoryLifecycle.Excluded)
        {
            return (correction with
            {
                Lifecycle = MemoryLifecycle.Disputed,
                LastCuratorRunId = command.RunId
            }, "The correction target was excluded; agent maintenance cannot replace it.");
        }

        if (target.Lifecycle == MemoryLifecycle.Superseded)
        {
            return (correction with
            {
                Lifecycle = MemoryLifecycle.Disputed,
                LastCuratorRunId = command.RunId
            }, "The correction target was already superseded; a stale view cannot fork current memory.");
        }

        var superseded = target with
        {
            Lifecycle = MemoryLifecycle.Superseded,
            SupersededByMemoryId = correction.Id,
            LastCuratorRunId = command.RunId
        };
        working[target.Id] = superseded;
        transitions.Add(new MemoryRecordTransition(
            target,
            superseded,
            $"Superseded by evidence-linked correction '{correction.Id}' without changing its authority."));

        return (correction with
        {
            Lifecycle = MemoryLifecycle.Active,
            LastCuratorRunId = command.RunId
        }, "Retained as an agent correction; it remains unverified until separate evidence supports it.");
    }

    public static IEnumerable<AgentMemoryRecord> ScopeVerificationCandidates(
        MemoryMaintenanceCommand command,
        IEnumerable<AgentMemoryRecord> records,
        IEnumerable<MemoryVerificationAssessment> existingAssessments)
    {
        if (MemoryScope.Classify(command.Project) != MemoryScopeKind.Project)
            return [];

        var lastExamined = existingAssessments
            .Where(assessment => assessment.Project == command.Project)
            .Where(assessment => assessment.ReportMemoryId == assessment.TargetMemoryId)
            .GroupBy(assessment => assessment.TargetMemoryId, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Max(assessment => assessment.ExaminedAtUtc),
                StringComparer.Ordinal);

        return records
            .Where(record => record.Project == command.Project && IsVerifiableTarget(record, command.StartedAtUtc))
            .OrderBy(record => lastExamined.GetValueOrDefault(record.Id))
            .ThenBy(record => record.SubmittedAtUtc)
            .ThenBy(record => record.Id, StringComparer.Ordinal);
    }

    private static MemoryMaintenancePlan PlanScopeVerification(
        MemoryMaintenanceCommand command,
        IReadOnlyList<AgentMemoryRecord> records,
        IReadOnlyList<TrustedVerificationExamination> examinations,
        IReadOnlyList<MemoryVerificationAssessment> existingAssessments)
    {
        if (MemoryScope.Classify(command.Project) != MemoryScopeKind.Project)
            return BuildPlan(command, 0, [], []);
        var eligible = command.EligibleVerificationItems
            ?? ScopeVerificationCandidates(command, records, existingAssessments).Count();
        var selected = command.VerificationCandidates.ToDictionary(record => record.Id, StringComparer.Ordinal);
        var byId = records.ToDictionary(record => record.Id, StringComparer.Ordinal);
        var transitions = new List<MemoryRecordTransition>();
        var assessments = new List<MemoryVerificationAssessment>();
        var assessmentsByClaim = IndexExaminedAssessments(command.Project, existingAssessments);
        var existingAssessmentIds = existingAssessments
            .Where(assessment => assessment.Project == command.Project)
            .Select(assessment => assessment.Id)
            .ToHashSet(StringComparer.Ordinal);
        var disputedTargets = records
            .Where(record => record.Project == command.Project && record.Lifecycle == MemoryLifecycle.Disputed)
            .Select(record => record.RelatedMemoryId)
            .OfType<string>()
            .ToHashSet(StringComparer.Ordinal);
        foreach (var examination in examinations
            .Where(examination => examination.ReportMemoryId == examination.TargetMemoryId)
            .DistinctBy(examination => examination.TargetMemoryId, StringComparer.Ordinal)
            .Take(command.MaxItems))
        {
            if (!selected.TryGetValue(examination.TargetMemoryId, out var snapshot)
                || snapshot.Project != command.Project
                || !IsVerifiableTarget(snapshot, command.StartedAtUtc)
                || TrustedVerificationIdentity.ClaimContentSha256(snapshot.Text) != examination.TargetContentSha256
                || string.IsNullOrWhiteSpace(examination.VerifierIdentity)
                || string.IsNullOrWhiteSpace(examination.VerifierPolicyVersion)
                || string.IsNullOrWhiteSpace(examination.Explanation)
                || examination.Status switch
                {
                    VerificationExaminationStatus.Examined =>
                        string.IsNullOrWhiteSpace(examination.ArtifactSha256)
                        || examination.Outcome is not (VerificationOutcome.Supports or VerificationOutcome.Refutes or VerificationOutcome.Stale),
                    VerificationExaminationStatus.Rejected or VerificationExaminationStatus.Unavailable =>
                        examination.Outcome is not null,
                    _ => true
                })
            {
                continue;
            }

            var assessment = ToAssessment(command, examination) with { OriginalRepositoryCitation = snapshot.Evidence };
            if (existingAssessmentIds.Contains(assessment.Id))
                continue;

            if (!byId.TryGetValue(examination.TargetMemoryId, out var target)
                || target.Project != command.Project
                || !IsVerifiableTarget(target, command.AppliedAtUtc ?? command.StartedAtUtc)
                || target.LastVerifierRunId != snapshot.LastVerifierRunId
                || target.Evidence != snapshot.Evidence
                || TrustedVerificationIdentity.ClaimContentSha256(target.Text) != examination.TargetContentSha256)
            {
                assessment = assessment with
                {
                    Status = VerificationExaminationStatus.Rejected,
                    Outcome = null,
                    Explanation = "The claim no longer matches the scope, eligibility, content, or evidence examined by the repository verifier."
                };
            }

            else if (assessment.Status == VerificationExaminationStatus.Examined
                && !HasRepositoryAnchor(snapshot.Evidence, assessment))
            {
                assessment = assessment with
                {
                    Status = VerificationExaminationStatus.Rejected,
                    Outcome = null,
                    Explanation = "The examination did not supply a concrete repository anchor for the cited path."
                };
            }

            if (target is null || assessment.Status != VerificationExaminationStatus.Examined)
            {
                assessments.Add(assessment);
                continue;
            }

            var applicable = assessmentsByClaim[(target.Id, assessment.TargetContentSha256)];
            var previousRepository = LatestRepositoryAssessment(target, applicable);
            // Use the same ordering for new and persisted assessments, including timestamp ties.
            if (previousRepository is not null && CompareRepositoryAssessments(assessment, previousRepository) < 0)
            {
                assessments.Add(assessment);
                continue;
            }

            if (assessment.Outcome == VerificationOutcome.Stale)
            {
                assessments.Add(assessment);
                transitions.Add(new MemoryRecordTransition(target, target with
                {
                    Lifecycle = MemoryLifecycle.Stale,
                    Verification = MemoryVerification.Unverified,
                    LastVerifierRunId = command.RunId
                }, assessment.Explanation));
                continue;
            }

            var (updated, reason) = ReconcileTrustedOutcomes(target, applicable, assessment, command.RunId);
            var repositoryOwnsDispute = !disputedTargets.Contains(target.Id)
                && (target.Lifecycle == MemoryLifecycle.Active
                    || previousRepository is { RepositoryIntroducedDispute: true }
                    && previousRepository.CuratorRunAtRepositoryDispute == target.LastCuratorRunId);
            assessments.Add(repositoryOwnsDispute && updated.Lifecycle == MemoryLifecycle.Disputed
                ? assessment with { RepositoryIntroducedDispute = true, CuratorRunAtRepositoryDispute = target.LastCuratorRunId }
                : assessment);
            if (repositoryOwnsDispute && updated.Verification == MemoryVerification.Supported)
                updated = updated with { Lifecycle = MemoryLifecycle.Active };

            transitions.Add(new MemoryRecordTransition(target, updated, $"{assessment.Explanation} {reason}"));
        }

        var plan = BuildPlan(command, Math.Max(eligible, assessments.Count), transitions, assessments);
        return plan with { Run = plan.Run with { ExaminedItems = assessments.Count } };
    }

    private static bool HasRepositoryAnchor(MemoryEvidence citation, MemoryVerificationAssessment examination)
    {
        var anchor = examination.Evidence;
        if (anchor.SourceType != "git" || anchor.SourceId.Length is not (40 or 64)
            || !anchor.SourceId.All(char.IsAsciiHexDigit) || examination.ArtifactSha256.Length != 64
            || !examination.ArtifactSha256.All(char.IsAsciiHexDigit))
            return false;

        var path = citation.Locator.Split('#', 2)[0];
        if (string.IsNullOrWhiteSpace(path) || path.Contains('\\')
            || path.Split('/').Any(part => part is "" or "." or ".." || part.Equals(".git", StringComparison.OrdinalIgnoreCase)))
            return false;
        if (examination.Outcome == VerificationOutcome.Stale)
            return anchor.Locator == path;

        var prefix = path + "#L";
        if (!anchor.Locator.StartsWith(prefix, StringComparison.Ordinal) || anchor.Sha256 != examination.ArtifactSha256)
            return false;
        var range = anchor.Locator[prefix.Length..].Split("-L", StringSplitOptions.None);
        return range.Length == 2 && int.TryParse(range[0], out var first) && first > 0
            && int.TryParse(range[1], out var last) && last >= first;
    }

    private static MemoryMaintenancePlan PlanVerifier(
        MemoryMaintenanceCommand command,
        IReadOnlyList<AgentMemoryRecord> records,
        IReadOnlyList<TrustedVerificationExamination> examinations,
        IReadOnlyList<MemoryVerificationAssessment> existingAssessments)
    {
        if (command.VerifyScope)
            return PlanScopeVerification(command, records, examinations, existingAssessments);

        var working = records.ToDictionary(record => record.Id, StringComparer.Ordinal);
        var examinationsByReport = examinations
            .GroupBy(examination => examination.ReportMemoryId, StringComparer.Ordinal)
            .ToDictionary(
                group => group.Key,
                group => group.Count() == 1
                    ? group.Single()
                    : throw new ArgumentException($"Multiple trusted examinations were supplied for report '{group.Key}'.", nameof(examinations)),
                StringComparer.Ordinal);
        var existingAssessmentIds = existingAssessments
            .Where(assessment => string.Equals(assessment.Project, command.Project, StringComparison.Ordinal))
            .Select(assessment => assessment.Id)
            .ToHashSet(StringComparer.Ordinal);
        var unavailableAttemptsByReport = existingAssessments
            .Where(assessment => assessment.Project == command.Project
                && assessment.Status == VerificationExaminationStatus.Unavailable)
            .ToLookup(assessment => assessment.ReportMemoryId, StringComparer.Ordinal);
        var verificationEvidence = records
            .Where(record => string.Equals(record.Project, command.Project, StringComparison.Ordinal))
            .Where(record => record.Kind == AgentMemoryKind.VerificationEvidence)
            .Where(record => record.Lifecycle == MemoryLifecycle.Active)
            .Where(record => record.LastVerifierRunId is null
                || record.Verification == MemoryVerification.Unverified
                    && string.Equals(record.Id, command.TargetReportMemoryId, StringComparison.Ordinal))
            .OrderBy(record => record.SubmittedAtUtc)
            .ThenBy(record => record.Id, StringComparer.Ordinal)
            .ToArray();
        var reportedTargetIds = verificationEvidence
            .Select(record => record.RelatedMemoryId)
            .OfType<string>()
            .ToHashSet(StringComparer.Ordinal);
        var unexaminedClaims = records
            .Where(record => string.Equals(record.Project, command.Project, StringComparison.Ordinal))
            .Where(record => record.Authority != MemoryAuthority.OwnerCorrection)
            .Where(IsRetrievableClaim)
            .Where(record => record.LastVerifierRunId is null)
            .Where(record => !reportedTargetIds.Contains(record.Id))
            .OrderBy(record => record.SubmittedAtUtc)
            .ThenBy(record => record.Id, StringComparer.Ordinal)
            .ToArray();
        var eligibleCount = verificationEvidence.Length + unexaminedClaims.Length;
        var transitions = new List<MemoryRecordTransition>();
        var assessments = new List<MemoryVerificationAssessment>();
        var affectedTargetIds = new HashSet<string>(StringComparer.Ordinal);
        var remaining = command.MaxItems;

        foreach (var evidence in verificationEvidence.Take(remaining))
        {
            if (!examinationsByReport.TryGetValue(evidence.Id, out var examination))
            {
                transitions.Add(new MemoryRecordTransition(
                    evidence,
                    evidence,
                    "Retained as a caller-reported verification signal only. No trusted reader examined the referenced evidence, so the report remains retryable and cannot change its target."));
                remaining--;
                continue;
            }

            ValidateExamination(evidence, examination, working);
            examination = EnforceUnavailableAttemptLimit(examination, unavailableAttemptsByReport[evidence.Id].Count());
            var assessment = ToAssessment(command, examination);
            if (existingAssessmentIds.Add(assessment.Id))
            {
                assessments.Add(assessment);
            }

            if (examination.Status == VerificationExaminationStatus.Examined)
            {
                var updatedEvidence = evidence with
                {
                    Verification = MemoryVerification.NotApplicable,
                    LastVerifierRunId = command.RunId
                };
                working[evidence.Id] = updatedEvidence;
                transitions.Add(new MemoryRecordTransition(
                    evidence,
                    updatedEvidence,
                    $"Trusted verifier '{examination.VerifierIdentity}' examined '{examination.Evidence.Locator}'. The target state is derived from durable applicable assessments, not the caller verdict."));
                affectedTargetIds.Add(examination.TargetMemoryId);
            }
            else if (examination.Status == VerificationExaminationStatus.Rejected)
            {
                var rejected = evidence with
                {
                    Verification = MemoryVerification.NotApplicable,
                    LastVerifierRunId = command.RunId
                };
                working[evidence.Id] = rejected;
                transitions.Add(new MemoryRecordTransition(
                    evidence,
                    rejected,
                    $"Trusted verifier '{examination.VerifierIdentity}' rejected the report without changing its target: {examination.Explanation}"));
            }
            else
            {
                var unavailable = evidence with { LastVerifierRunId = command.RunId };
                working[evidence.Id] = unavailable;
                transitions.Add(new MemoryRecordTransition(
                    evidence,
                    unavailable,
                    $"Trusted verifier '{examination.VerifierIdentity}' could not examine the referenced evidence. Automatic retries stop; an explicit new bounded attempt may target this report: {examination.Explanation}"));
            }

            remaining--;
        }

        var assessmentsByClaim = IndexExaminedAssessments(command.Project, existingAssessments.Concat(assessments));
        foreach (var targetId in affectedTargetIds.OrderBy(id => id, StringComparer.Ordinal))
        {
            if (!working.TryGetValue(targetId, out var target)
                || !IsVerifiableTarget(target, command.StartedAtUtc))
            {
                continue;
            }

            var applicable = assessmentsByClaim[(target.Id, TrustedVerificationIdentity.ClaimContentSha256(target.Text))];
            var repository = LatestRepositoryAssessment(target, applicable);
            var (updated, reason) = ReconcileTrustedOutcomes(target, applicable, repository, command.RunId);
            if (updated != target)
                transitions.Add(new MemoryRecordTransition(target, updated, reason));
        }

        if (remaining > 0)
        {
            foreach (var claim in unexaminedClaims
                .Take(remaining))
            {
                var updated = claim with { LastVerifierRunId = command.RunId };
                transitions.Add(new MemoryRecordTransition(
                    claim,
                    updated,
                    "No trusted verifier examined the underlying evidence; the claim remains explicitly unverified."));
            }
        }

        return BuildPlan(command, eligibleCount, transitions, assessments);
    }

    private static void ValidateExamination(
        AgentMemoryRecord report,
        TrustedVerificationExamination examination,
        IReadOnlyDictionary<string, AgentMemoryRecord> records)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(examination.VerifierIdentity);
        ArgumentException.ThrowIfNullOrWhiteSpace(examination.ArtifactSha256);
        ArgumentException.ThrowIfNullOrWhiteSpace(examination.VerifierPolicyVersion);
        ArgumentException.ThrowIfNullOrWhiteSpace(examination.Explanation);
        if (!string.Equals(examination.ReportMemoryId, report.Id, StringComparison.Ordinal)
            || !string.Equals(examination.TargetMemoryId, report.RelatedMemoryId, StringComparison.Ordinal)
            || !Equals(examination.Evidence, report.Evidence))
        {
            throw new ArgumentException($"Trusted examination for '{report.Id}' does not match the submitted report boundary.", nameof(examination));
        }

        if (examination.Status == VerificationExaminationStatus.Examined
            && examination.Outcome is not (VerificationOutcome.Supports or VerificationOutcome.Refutes))
        {
            throw new ArgumentException($"Examined verification report '{report.Id}' requires an outcome.", nameof(examination));
        }

        if (examination.Status == VerificationExaminationStatus.Examined
            && (!records.TryGetValue(examination.TargetMemoryId, out var target)
                || !string.Equals(target.Project, report.Project, StringComparison.Ordinal)
                || !string.Equals(
                    examination.TargetContentSha256,
                    TrustedVerificationIdentity.ClaimContentSha256(target.Text),
                    StringComparison.Ordinal)))
        {
            throw new ArgumentException(
                $"Examined verification report '{report.Id}' does not match the current target content boundary.",
                nameof(examination));
        }

        if (examination.Status != VerificationExaminationStatus.Examined && examination.Outcome is not null)
        {
            throw new ArgumentException($"Non-examined verification report '{report.Id}' cannot declare a trusted outcome.", nameof(examination));
        }
    }

    private static ILookup<(string TargetId, string ContentDigest), MemoryVerificationAssessment> IndexExaminedAssessments(
        string project, IEnumerable<MemoryVerificationAssessment> assessments) =>
        assessments.Where(assessment => assessment.Project == project)
            .DistinctBy(assessment => assessment.Id, StringComparer.Ordinal)
            .Where(assessment => assessment.Status == VerificationExaminationStatus.Examined)
            .ToLookup(assessment => (assessment.TargetMemoryId, assessment.TargetContentSha256));

    private static MemoryVerificationAssessment? LatestRepositoryAssessment(
        AgentMemoryRecord target, IEnumerable<MemoryVerificationAssessment> applicable)
    {
        MemoryVerificationAssessment? latest = null;
        foreach (var assessment in applicable)
        {
            if (assessment.ReportMemoryId == assessment.TargetMemoryId
                && assessment.Outcome is VerificationOutcome.Supports or VerificationOutcome.Refutes or VerificationOutcome.Stale
                && target.Evidence == assessment.OriginalRepositoryCitation
                && HasRepositoryAnchor(target.Evidence, assessment)
                && (latest is null || CompareRepositoryAssessments(assessment, latest) > 0))
            {
                latest = assessment;
            }
        }

        return latest;
    }

    private static int CompareRepositoryAssessments(
        MemoryVerificationAssessment first, MemoryVerificationAssessment second)
    {
        var order = first.ExaminedAtUtc.CompareTo(second.ExaminedAtUtc);
        return order == 0 ? StringComparer.Ordinal.Compare(first.Id, second.Id) : order;
    }

    private static (AgentMemoryRecord Updated, string Reason) ReconcileTrustedOutcomes(
        AgentMemoryRecord target,
        IEnumerable<MemoryVerificationAssessment> applicable,
        MemoryVerificationAssessment? repository,
        string runId)
    {
        var syntheticOutcomes = applicable
            .Where(assessment => assessment.ReportMemoryId != assessment.TargetMemoryId)
            .Select(assessment => assessment.Outcome)
            .Where(outcome => outcome is VerificationOutcome.Supports or VerificationOutcome.Refutes)
            .ToArray();
        var repositoryOutcome = repository?.Outcome is VerificationOutcome.Supports or VerificationOutcome.Refutes
            ? repository.Outcome : null;
        var count = syntheticOutcomes.Length + (repositoryOutcome.HasValue ? 1 : 0);
        if (count == 0)
            return (target, string.Empty);

        var supports = repositoryOutcome == VerificationOutcome.Supports || syntheticOutcomes.Contains(VerificationOutcome.Supports);
        var refutes = repositoryOutcome == VerificationOutcome.Refutes || syntheticOutcomes.Contains(VerificationOutcome.Refutes);
        var verification = supports && refutes ? MemoryVerification.Contested
            : supports ? MemoryVerification.Supported : MemoryVerification.Refuted;

        return (target with
        {
            Lifecycle = refutes ? MemoryLifecycle.Disputed : target.Lifecycle,
            Verification = verification,
            LastVerifierRunId = runId
        }, verification == MemoryVerification.Contested
            ? $"Distinct trusted assessments disagree for this claim; all {count} applicable assessments remain inspectable and the claim remains disputed."
            : $"Derived {verification} from {count} durable trusted assessment(s).");
    }

    private static TrustedVerificationExamination EnforceUnavailableAttemptLimit(
        TrustedVerificationExamination examination,
        int unavailableAttempts)
    {
        return examination.Status != VerificationExaminationStatus.Unavailable
            || unavailableAttempts < TrustedVerificationPolicy.MaximumUnavailableAttemptsPerReport
            ? examination
            : examination with
            {
                Status = VerificationExaminationStatus.Rejected,
                Outcome = null,
                VerifierPolicyVersion = TrustedVerificationPolicy.BoundedUnavailablePolicyVersion,
                Explanation = $"The report reached the bounded limit of {TrustedVerificationPolicy.MaximumUnavailableAttemptsPerReport} unavailable evidence attempts."
            };
    }

    private static MemoryVerificationAssessment ToAssessment(
        MemoryMaintenanceCommand command,
        TrustedVerificationExamination examination) => new()
        {
            Id = command.VerifyScope
                ? $"{command.RunId}:{examination.TargetMemoryId}:assessment"
                : examination.Status == VerificationExaminationStatus.Examined
                    ? TrustedVerificationIdentity.AssessmentId(examination)
                    : $"{command.RunId}:{examination.ReportMemoryId}:{examination.Status}:assessment",
            RunId = command.RunId,
            Project = command.Project,
            ReportMemoryId = examination.ReportMemoryId,
            TargetMemoryId = examination.TargetMemoryId,
            Status = examination.Status,
            Outcome = examination.Outcome,
            VerifierIdentity = examination.VerifierIdentity,
            Evidence = examination.Evidence,
            ArtifactSha256 = examination.ArtifactSha256,
            TargetContentSha256 = examination.TargetContentSha256,
            VerifierPolicyVersion = examination.VerifierPolicyVersion,
            ExaminedAtUtc = examination.ExaminedAtUtc,
            Explanation = examination.Explanation
        };

    private static bool IsVerifiableTarget(AgentMemoryRecord target, DateTimeOffset startedAtUtc) =>
        target.Authority != MemoryAuthority.OwnerCorrection
        && IsRetrievableClaim(target)
        && (target.ValidUntilUtc is null || target.ValidUntilUtc > startedAtUtc);

    private static bool IsRetrievableClaim(AgentMemoryRecord record) =>
        record.Kind is AgentMemoryKind.Observation or AgentMemoryKind.ReportedOutcome or AgentMemoryKind.Correction
        && record.Lifecycle is MemoryLifecycle.Active or MemoryLifecycle.Disputed;

    private static bool IsDuplicate(AgentMemoryRecord record, AgentMemoryRecord candidate)
    {
        if (!string.Equals(
            AgentMemoryFactory.CanonicalText(candidate.Text),
            AgentMemoryFactory.CanonicalText(record.Text),
            StringComparison.Ordinal))
        {
            return false;
        }

        return record.Kind != AgentMemoryKind.VerificationEvidence
            || string.Equals(record.RelatedMemoryId, candidate.RelatedMemoryId, StringComparison.Ordinal)
                && record.VerificationOutcome == candidate.VerificationOutcome
                && Equals(record.Evidence, candidate.Evidence);
    }

    private static MemoryMaintenancePlan BuildPlan(
        MemoryMaintenanceCommand command,
        int eligibleItems,
        IReadOnlyList<MemoryRecordTransition> transitions,
        IReadOnlyList<MemoryVerificationAssessment> assessments)
    {
        var run = new MemoryMaintenanceRun
        {
            Id = command.RunId,
            Project = command.Project,
            Role = command.Role,
            MaxItems = command.MaxItems,
            EligibleItems = eligibleItems,
            ExaminedItems = Math.Min(eligibleItems, command.MaxItems),
            ChangedItems = transitions.Count(transition => transition.Before != transition.After),
            DuplicateItems = transitions.Count(transition => transition.After.Lifecycle == MemoryLifecycle.Duplicate),
            ExcludedItems = transitions.Count(transition => transition.After.Lifecycle == MemoryLifecycle.Excluded),
            StaleItems = transitions.Count(transition => transition.After.Lifecycle == MemoryLifecycle.Stale),
            SupportedItems = command.Role == MaintenanceRole.TagBackfill ? 0 : transitions.Count(transition => transition.After.Verification == MemoryVerification.Supported),
            RefutedItems = command.Role == MaintenanceRole.TagBackfill ? 0 : transitions.Count(transition => transition.After.Verification == MemoryVerification.Refuted),
            ContestedItems = command.Role == MaintenanceRole.TagBackfill ? 0 : transitions.Count(transition => transition.After.Verification == MemoryVerification.Contested),
            UnsupportedItems = transitions.Count(transition =>
                transition.After.LastVerifierRunId == command.RunId
                && transition.After.Verification == MemoryVerification.Unverified
                && transition.After.Kind != AgentMemoryKind.VerificationEvidence
                && (!command.VerifyScope || transition.After.Lifecycle != MemoryLifecycle.Stale)),
            UnavailableEvidenceItems = assessments.Count(assessment =>
                assessment.Status == VerificationExaminationStatus.Unavailable),
            BudgetExhausted = eligibleItems > command.MaxItems,
            StartedAtUtc = command.StartedAtUtc,
            CompletedAtUtc = command.StartedAtUtc
        };

        return new MemoryMaintenancePlan(run, transitions, assessments);
    }
}
