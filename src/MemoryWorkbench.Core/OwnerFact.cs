using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace MemoryWorkbench.Core;

public enum FactDisposition { Transition, FalseAttribution, Forget }

public sealed record OwnerFactDecision(
    string FactKey, FactDisposition Disposition, DateTimeOffset EffectiveAtUtc,
    string ExpectedRevision, string RequestDigest, string[] AliasDigests);

public sealed record OwnerFactReceipt(string MemoryId, string Revision, DateTimeOffset RecordedAtUtc);

// The owner binds a fact to a target, stable key and explicit vocabulary.
// No model classification, source actor or caller-supplied key can override a binding.
public sealed partial class OwnerFactIndex
{
    private readonly HashSet<string> _texts = new(StringComparer.Ordinal);
    private readonly HashSet<string> _aliases = new(StringComparer.Ordinal);
    private readonly HashSet<string> _keys = new(StringComparer.Ordinal);
    private readonly HashSet<string> _ids = new(StringComparer.Ordinal);
    private readonly HashSet<(string Source, string Locator)> _sources = [];
    private readonly HashSet<(string Text, string Source, string Locator)> _duplicates = [];
    private readonly HashSet<string> _historical = new(StringComparer.Ordinal);
    private readonly HashSet<string> _hidden = new(StringComparer.Ordinal);
    private readonly HashSet<string> _forgotten = new(StringComparer.Ordinal);

    [GeneratedRegex(@"[\p{L}\p{M}\p{N}]+", RegexOptions.CultureInvariant)]
    private static partial Regex Words();

    public static string Digest(string value) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    public static string Revision(AgentMemoryRecord record) =>
        Digest(JsonSerializer.Serialize(record));

    public static string AliasDigest(string value) =>
        Digest(value.Normalize().ToUpperInvariant());

    public static bool IsWord(string value) => Words().Match(value).Length == value.Length;

    public OwnerFactIndex(IEnumerable<AgentMemoryRecord> records) : this(records, includeReplays: true) { }

    internal OwnerFactIndex(IEnumerable<AgentMemoryRecord> records, bool includeReplays,
        IReadOnlyDictionary<string, SemanticCuratorAssessment>? pendingAdvice = null)
    {
        var byId = records.ToDictionary(record => record.Id, StringComparer.Ordinal);
        foreach (var owner in byId.Values.Where(record => record.Authority == MemoryAuthority.OwnerCorrection))
        {
            _ids.Add(owner.Id);
            _sources.Add((owner.Evidence.SourceId, owner.Evidence.Locator));
            if (owner.Decision?.Disposition != FactDisposition.Forget)
                _texts.Add(AgentMemoryFactory.CanonicalText(owner.Text));
            if (owner.Decision is { } decision)
            {
                _keys.Add(decision.FactKey);
                _aliases.UnionWith(decision.AliasDigests);
            }

            if (owner.RelatedMemoryId is not { } targetId || !byId.TryGetValue(targetId, out var target))
                continue;
            _historical.Add(targetId);
            var withdrawal = owner.Decision?.Disposition == FactDisposition.Forget;
            if (withdrawal)
                _forgotten.Add(owner.Id);

            foreach (var member in Lineage(byId, target))
            {
                _ids.Add(member.Id);
                _texts.Add(AgentMemoryFactory.CanonicalText(member.Text));
                _sources.Add((member.Evidence.SourceId, member.Evidence.Locator));
                if (withdrawal)
                    _forgotten.Add(member.Id);
                if (member.Id == targetId && owner.Decision?.Disposition == FactDisposition.FalseAttribution)
                    _hidden.Add(member.Id);
            }
        }

        // Resolve replay chains independently of submission order and lifecycle.
        // Untrusted links propagate only to descendants. A replay must never
        // bind its own text or source to an unrelated record.
        if (!includeReplays || _ids.Count == 0)
            return;

        // DuplicateOfMemoryId is curator-assigned, never caller supplied.
        // Keep exact replay identities for duplicates of the bound chain.
        // Neither wording nor evidence alone can extend owner authority.
        // Retirement changes lifecycle but preserves the curator's link.
        foreach (var duplicate in byId.Values.Where(item =>
                     item.DuplicateOfMemoryId is { } id && _ids.Contains(id)))
            _duplicates.Add((AgentMemoryFactory.CanonicalText(duplicate.Text),
                duplicate.Evidence.SourceId, duplicate.Evidence.Locator));

        bool expanded;
        do
        {
            expanded = false;
            foreach (var record in byId.Values)
            {
                if (_ids.Contains(record.Id))
                    continue;
                // Resolve stale advice before the batch so even earlier descendants
                // cannot supersede a pending replay while its link is being assigned.
                var linkedByAdvice = record.Lifecycle == MemoryLifecycle.Pending
                    && pendingAdvice is not null && pendingAdvice.TryGetValue(record.Id, out var advice)
                    && advice.Relation != SemanticCuratorRelation.Distinct
                    && advice.TargetMemoryId is { } id && _ids.Contains(id);
                if (!linkedByAdvice && !Blocks(record))
                    continue;

                _ids.Add(record.Id);
                expanded = true;
            }
        } while (expanded);
    }

    private static IEnumerable<AgentMemoryRecord> Lineage(
        IReadOnlyDictionary<string, AgentMemoryRecord> byId, AgentMemoryRecord target)
    {
        var visited = new HashSet<string>(StringComparer.Ordinal);
        while (visited.Add(target.Id))
        {
            yield return target;
            if (target.RelatedMemoryId is not { } prior || !byId.TryGetValue(prior, out var previous)
                || previous.SupersededByMemoryId != target.Id)
                yield break;
            target = previous;
        }
    }

    public static bool ReusesEvidence(IEnumerable<AgentMemoryRecord> records, AgentMemoryRecord target,
        MemoryEvidence evidence) =>
        Lineage(records.ToDictionary(record => record.Id, StringComparer.Ordinal), target)
            .Any(member => member.Evidence.SourceId == evidence.SourceId && member.Evidence.Locator == evidence.Locator);

    // A locator can acquire a second claim long after deduplication. If an
    // owner binds that claim, keep one independently sourced representative
    // of the unrelated active claim. Never reopen an owner target or replay.
    public IEnumerable<AgentMemoryRecord> RebindDuplicates(
        IReadOnlyList<AgentMemoryRecord> records, OwnerFactIndex before, DateTimeOffset now)
    {
        var active = records.Where(item => item.Lifecycle == MemoryLifecycle.Active
                && item.Kind is AgentMemoryKind.Observation or AgentMemoryKind.ReportedOutcome
                && (item.ValidUntilUtc is null || item.ValidUntilUtc > now)
                && !_historical.Contains(item.Id) && !before.Blocks(item) && Blocks(item))
            .ToDictionary(item => item.Id, StringComparer.Ordinal);
        if (active.Count == 0)
            yield break;

        var representatives = records.Where(item => item.Lifecycle == MemoryLifecycle.Active
                && (item.ValidUntilUtc is null || item.ValidUntilUtc > now) && !Blocks(item))
            .ToList();
        foreach (var group in records.Where(item => item.Lifecycle == MemoryLifecycle.Duplicate
                     && item.DuplicateOfMemoryId is not null).GroupBy(item => item.DuplicateOfMemoryId!))
        {
            if (!active.TryGetValue(group.Key, out var previous))
                continue;
            var independent = group.Where(item => item.Kind == previous.Kind
                    && item.Authority == previous.Authority && item.Verification == MemoryVerification.Unverified
                    && (item.ValidUntilUtc is null || item.ValidUntilUtc > now)
                    && !Blocks(previous with { Evidence = item.Evidence })
                    && !Blocks(item with { DuplicateOfMemoryId = null }))
                .OrderBy(item => item.SubmittedAtUtc).ThenBy(item => item.Id, StringComparer.Ordinal).ToArray();
            if (independent.Length == 0)
                continue;
            var texts = independent.Select(item => AgentMemoryFactory.CanonicalText(item.Text))
                .ToHashSet(StringComparer.Ordinal);
            var representative = representatives.FirstOrDefault(item => item.Kind == previous.Kind
                && texts.Contains(AgentMemoryFactory.CanonicalText(item.Text)));
            if (representative is null)
            {
                representative = independent[0] with { Lifecycle = MemoryLifecycle.Active, DuplicateOfMemoryId = null };
                representatives.Add(representative);
                yield return representative;
            }
            foreach (var alternative in independent.Where(item => item.Id != representative.Id))
                yield return alternative with { DuplicateOfMemoryId = representative.Id };
        }
    }

    public bool IsProtected(string id) => _ids.Contains(id);

    public static bool ConflictsWithOtherFact(
        IReadOnlyList<AgentMemoryRecord> records, AgentMemoryRecord correction, AgentMemoryRecord target)
    {
        var otherRecords = records.Where(record => record.Id != target.Id
            && (record.Authority != MemoryAuthority.OwnerCorrection || record.FactKey != correction.FactKey))
            .ToArray();
        // An untrusted replay link or hint cannot veto an owner amendment.
        // Admission separately checks ordinary targets against the full index.
        var otherFacts = new OwnerFactIndex(otherRecords, includeReplays: false);
        if (otherFacts.Matches(target) || (correction.Decision?.Disposition != FactDisposition.Forget
            && otherFacts.Matches(correction)))
            return true;

        var proposed = new OwnerFactIndex([correction, target]);
        return otherRecords.Any(record => record.Authority == MemoryAuthority.OwnerCorrection
            && (proposed.Matches(record)
                || record.RelatedMemoryId is { } id && otherRecords.Any(prior => prior.Id == id
                    && proposed.Matches(prior, includeKey: prior.Authority == MemoryAuthority.OwnerCorrection))
                || record.Decision is { } decision
                    && decision.AliasDigests.Intersect(correction.Decision!.AliasDigests).Any()));
    }

    public bool IsForgotten(string id) => _forgotten.Contains(id);
    public bool IsHidden(string id) => _hidden.Contains(id) || IsForgotten(id);
    public bool IsHistoricalTarget(string id) => _historical.Contains(id) && !IsHidden(id);

    public bool Blocks(AgentMemoryRecord record) =>
        record.Authority != MemoryAuthority.OwnerCorrection && (record.IsProtectedReplay || Matches(record));

    private bool Matches(AgentMemoryRecord record, bool includeKey = true) =>
        includeKey && record.FactKey is { } key && _keys.Contains(key)
        || record.RelatedMemoryId is { } target && _ids.Contains(target)
        || record.DuplicateOfMemoryId is { } duplicate && _ids.Contains(duplicate)
        || Blocks(record.Text, record.Evidence.SourceId, record.Evidence.Locator);

    public bool Blocks(string text, string source, string locator) =>
        _sources.Contains((source, locator)) || MatchesText(text)
        || _duplicates.Count > 0 && _duplicates.Contains((AgentMemoryFactory.CanonicalText(text), source, locator));

    public bool Blocks(KnowledgeCandidate candidate) =>
        Blocks(candidate.Text, candidate.SourceId, candidate.SourceRecordId)
        || Blocks(candidate.Text, candidate.SourceId, candidate.EvidenceLink)
        || candidate.EvidenceRecordIds.Any(id => Blocks(candidate.Text, candidate.SourceId, id));

    private bool MatchesText(string text) =>
        _texts.Count > 0 && (_texts.Contains(AgentMemoryFactory.CanonicalText(text))
            || _aliases.Count > 0 && Words().Matches(text.Normalize()).Any(word => _aliases.Contains(AliasDigest(word.Value))));
}
