namespace MemoryWorkbench.Core;

public enum MaintenanceRole
{
    Curator,
    Verifier
}

public sealed record MemoryMaintenanceCommand(
    string RunId,
    string Project,
    MaintenanceRole Role,
    int MaxItems,
    DateTimeOffset StartedAtUtc);

public sealed record MemoryRecordTransition(
    AgentMemoryRecord Before,
    AgentMemoryRecord After,
    string Reason);

public sealed record MemoryMaintenancePlan(
    MemoryMaintenanceRun Run,
    IReadOnlyList<MemoryRecordTransition> Transitions);

public sealed record MemoryMaintenanceRun
{
    public required string Id { get; init; }
    public required string Project { get; init; }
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
    public required int UnsupportedItems { get; init; }
    public required bool BudgetExhausted { get; init; }
    public required DateTimeOffset StartedAtUtc { get; init; }
    public required DateTimeOffset CompletedAtUtc { get; init; }
}

public sealed class MemoryMaintenancePlanner
{
    public MemoryMaintenancePlan Plan(
        MemoryMaintenanceCommand command,
        IReadOnlyList<AgentMemoryRecord> records)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(command.RunId);
        ArgumentException.ThrowIfNullOrWhiteSpace(command.Project);
        if (command.MaxItems is < 1 or > 1000)
        {
            throw new ArgumentOutOfRangeException(nameof(command), "Maintenance max items must be between 1 and 1000.");
        }

        return command.Role switch
        {
            MaintenanceRole.Curator => PlanCurator(command, records),
            MaintenanceRole.Verifier => PlanVerifier(command, records),
            _ => throw new ArgumentOutOfRangeException(nameof(command))
        };
    }

    private static MemoryMaintenancePlan PlanCurator(
        MemoryMaintenanceCommand command,
        IReadOnlyList<AgentMemoryRecord> records)
    {
        var working = records.ToDictionary(record => record.Id, StringComparer.Ordinal);
        var eligible = records
            .Where(record => string.Equals(record.Project, command.Project, StringComparison.Ordinal))
            .Where(record => record.Lifecycle == MemoryLifecycle.Pending
                || record.Lifecycle is MemoryLifecycle.Active or MemoryLifecycle.Disputed
                    && record.ValidUntilUtc is { } validUntil
                    && validUntil <= command.StartedAtUtc)
            .OrderBy(record => record.SubmittedAtUtc)
            .ThenBy(record => record.Id, StringComparer.Ordinal)
            .ToArray();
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
            else if (record.Kind == AgentMemoryKind.Correction)
            {
                (updated, reason) = CurateCorrection(record, command, working, transitions);
            }
            else
            {
                var duplicate = working.Values
                    .Where(candidate => candidate.Id != record.Id)
                    .Where(candidate => string.Equals(candidate.Project, record.Project, StringComparison.Ordinal))
                    .Where(candidate => candidate.Kind == record.Kind)
                    .Where(candidate => candidate.Lifecycle is MemoryLifecycle.Active or MemoryLifecycle.Disputed)
                    .FirstOrDefault(candidate => IsDuplicate(record, candidate));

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

            working[record.Id] = updated;
            transitions.Add(new MemoryRecordTransition(record, updated, reason));
        }

        return BuildPlan(command, eligible.Length, transitions);
    }

    private static (AgentMemoryRecord Updated, string Reason) CurateCorrection(
        AgentMemoryRecord correction,
        MemoryMaintenanceCommand command,
        IDictionary<string, AgentMemoryRecord> working,
        ICollection<MemoryRecordTransition> transitions)
    {
        if (correction.RelatedMemoryId is null || !working.TryGetValue(correction.RelatedMemoryId, out var target))
        {
            return (correction with
            {
                Lifecycle = MemoryLifecycle.Disputed,
                LastCuratorRunId = command.RunId
            }, "The correction target does not exist; the correction cannot silently replace another record.");
        }

        if (target.Authority == MemoryAuthority.OwnerCorrection)
        {
            return (correction with
            {
                Lifecycle = MemoryLifecycle.Disputed,
                LastCuratorRunId = command.RunId
            }, "Agent maintenance cannot supersede an owner correction.");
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

    private static MemoryMaintenancePlan PlanVerifier(
        MemoryMaintenanceCommand command,
        IReadOnlyList<AgentMemoryRecord> records)
    {
        var verificationEvidence = records
            .Where(record => string.Equals(record.Project, command.Project, StringComparison.Ordinal))
            .Where(record => record.Kind == AgentMemoryKind.VerificationEvidence)
            .Where(record => record.Lifecycle == MemoryLifecycle.Active)
            .Where(record => record.LastVerifierRunId is null)
            .OrderBy(record => record.SubmittedAtUtc)
            .ThenBy(record => record.Id, StringComparer.Ordinal)
            .ToArray();
        var unexaminedClaims = records
            .Where(record => string.Equals(record.Project, command.Project, StringComparison.Ordinal))
            .Where(IsRetrievableClaim)
            .Where(record => record.LastVerifierRunId is null)
            .OrderBy(record => record.SubmittedAtUtc)
            .ThenBy(record => record.Id, StringComparer.Ordinal)
            .ToArray();
        var eligibleCount = verificationEvidence.Length + unexaminedClaims.Length;
        var transitions = new List<MemoryRecordTransition>();
        var remaining = command.MaxItems;

        foreach (var evidence in verificationEvidence.Take(remaining))
        {
            var updatedEvidence = evidence with
            {
                Verification = MemoryVerification.NotApplicable,
                LastVerifierRunId = command.RunId
            };
            transitions.Add(new MemoryRecordTransition(
                evidence,
                updatedEvidence,
                "Retained as a caller-reported verification signal only. The evidence was not examined, so it cannot change the target's verification state."));
            remaining--;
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

        return BuildPlan(command, eligibleCount, transitions);
    }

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
        IReadOnlyList<MemoryRecordTransition> transitions)
    {
        var run = new MemoryMaintenanceRun
        {
            Id = command.RunId,
            Project = command.Project,
            Role = command.Role,
            MaxItems = command.MaxItems,
            EligibleItems = eligibleItems,
            ExaminedItems = Math.Min(eligibleItems, command.MaxItems),
            ChangedItems = transitions.Count,
            DuplicateItems = transitions.Count(transition => transition.After.Lifecycle == MemoryLifecycle.Duplicate),
            ExcludedItems = transitions.Count(transition => transition.After.Lifecycle == MemoryLifecycle.Excluded),
            StaleItems = transitions.Count(transition => transition.After.Lifecycle == MemoryLifecycle.Stale),
            SupportedItems = transitions.Count(transition => transition.After.Verification == MemoryVerification.Supported),
            RefutedItems = transitions.Count(transition => transition.After.Verification == MemoryVerification.Refuted),
            UnsupportedItems = transitions.Count(transition =>
                transition.After.LastVerifierRunId == command.RunId
                && transition.After.Verification == MemoryVerification.Unverified
                && transition.After.Kind != AgentMemoryKind.VerificationEvidence),
            BudgetExhausted = eligibleItems > command.MaxItems,
            StartedAtUtc = command.StartedAtUtc,
            CompletedAtUtc = command.StartedAtUtc
        };

        return new MemoryMaintenancePlan(run, transitions);
    }
}
