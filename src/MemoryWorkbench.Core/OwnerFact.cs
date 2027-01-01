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
    private readonly HashSet<(string Text, string Source, string Locator)> _pendingDuplicates = [];
    private readonly HashSet<string> _advisedDuplicates = new(StringComparer.Ordinal);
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

    public OwnerFactIndex(IEnumerable<AgentMemoryRecord> records, CancellationToken cancellationToken = default)
        : this(records, includeReplays: true, cancellationToken: cancellationToken) { }

    // Discussion items have no memory links. Only bound identities and exact
    // duplicates can match their text and provenance.
    public static OwnerFactIndex ForDiscussion(IEnumerable<AgentMemoryRecord> bindings, CancellationToken cancellationToken) =>
        new(bindings, includeReplays: true, cancellationToken: cancellationToken, discussionOnly: true);

    internal OwnerFactIndex(IEnumerable<AgentMemoryRecord> records, bool includeReplays,
        IReadOnlyDictionary<string, SemanticCuratorAssessment>? pendingAdvice = null,
        CancellationToken cancellationToken = default, bool discussionOnly = false)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var byId = new Dictionary<string, AgentMemoryRecord>(StringComparer.Ordinal);
        foreach (var record in records)
        {
            cancellationToken.ThrowIfCancellationRequested();
            byId.Add(record.Id, record);
        }

        var bound = new HashSet<string>(StringComparer.Ordinal);
        foreach (var owner in byId.Values)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (owner.Authority != MemoryAuthority.OwnerCorrection)
                continue;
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

            if (owner.Decision?.Disposition == FactDisposition.FalseAttribution)
                _hidden.Add(targetId);
            foreach (var member in Lineage(byId, target))
            {
                cancellationToken.ThrowIfCancellationRequested();
                // Each predecessor has one prior link. Visit a shared suffix
                // at most twice, once for binding and once for withdrawal.
                var newlyForgotten = withdrawal && _forgotten.Add(member.Id);
                if (!bound.Add(member.Id) && !newlyForgotten)
                    break;
                _ids.Add(member.Id);
                _texts.Add(AgentMemoryFactory.CanonicalText(member.Text));
                _sources.Add((member.Evidence.SourceId, member.Evidence.Locator));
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
        foreach (var duplicate in byId.Values)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (duplicate.DuplicateOfMemoryId is { } id && _ids.Contains(id))
                _duplicates.Add(Identity(duplicate.Text, duplicate.Evidence));
            if (duplicate.Lifecycle == MemoryLifecycle.Pending && duplicate.Kind == AgentMemoryKind.Observation
                && pendingAdvice is not null && pendingAdvice.TryGetValue(duplicate.Id, out var assessment)
                && assessment.Relation == SemanticCuratorRelation.SemanticDuplicate
                && assessment.TargetMemoryId is { } advisedId && _ids.Contains(advisedId))
            {
                // Protect retries before the first transition, without making
                // the advised observation a replay of its own pending identity.
                _pendingDuplicates.Add(Identity(duplicate.Text, duplicate.Evidence));
                _advisedDuplicates.Add(duplicate.Id);
            }
        }
        if (discussionOnly)
            return;

        var children = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var queue = new Queue<string>();
        foreach (var record in byId.Values)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_ids.Contains(record.Id) || Blocks(record))
            {
                _ids.Add(record.Id);
                queue.Enqueue(record.Id);
                continue;
            }

            Link(record.RelatedMemoryId, record.Id);
            Link(record.DuplicateOfMemoryId, record.Id);
            if (record.Lifecycle == MemoryLifecycle.Pending && pendingAdvice is not null
                && pendingAdvice.TryGetValue(record.Id, out var advice)
                && advice.Relation != SemanticCuratorRelation.Distinct)
                Link(advice.TargetMemoryId, record.Id);
        }

        while (queue.TryDequeue(out var parent))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!children.TryGetValue(parent, out var descendants))
                continue;
            foreach (var child in descendants)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (_ids.Add(child))
                    queue.Enqueue(child);
            }
        }

        void Link(string? parent, string child)
        {
            if (parent is null)
                return;
            if (!children.TryGetValue(parent, out var list))
                children[parent] = list = [];
            list.Add(child);
        }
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

    private static IEnumerable<AgentMemoryRecord> Scan(IEnumerable<AgentMemoryRecord> records,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        foreach (var record in records)
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return record;
        }
    }

    public static bool ReusesEvidence(IEnumerable<AgentMemoryRecord> records, AgentMemoryRecord target,
        MemoryEvidence evidence, CancellationToken cancellationToken = default) =>
        Scan(Lineage(Scan(records, cancellationToken).ToDictionary(record => record.Id, StringComparer.Ordinal), target),
            cancellationToken)
            .Any(member => member.Evidence.SourceId == evidence.SourceId && member.Evidence.Locator == evidence.Locator);

    // A locator can acquire a second claim long after deduplication. If an
    // owner binds that claim, keep one independently sourced representative
    // of the unrelated active claim. Never reopen an owner target or replay.
    public IEnumerable<AgentMemoryRecord> RebindDuplicates(
        IReadOnlyList<AgentMemoryRecord> records, OwnerFactIndex before, DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        var active = Scan(records, cancellationToken).Where(item => item.Lifecycle == MemoryLifecycle.Active
                && item.Kind is AgentMemoryKind.Observation or AgentMemoryKind.ReportedOutcome
                && (item.ValidUntilUtc is null || item.ValidUntilUtc > now)
                && !_historical.Contains(item.Id) && !before.Blocks(item) && Blocks(item))
            .ToDictionary(item => item.Id, StringComparer.Ordinal);
        if (active.Count == 0)
            yield break;

        var representatives = new Dictionary<(AgentMemoryKind, string), (int Order, AgentMemoryRecord Item)>();
        var order = 0;
        foreach (var item in Scan(records, cancellationToken))
        {
            if (item.Lifecycle == MemoryLifecycle.Active
                && (item.ValidUntilUtc is null || item.ValidUntilUtc > now) && !Blocks(item))
                representatives.TryAdd((item.Kind, AgentMemoryFactory.CanonicalText(item.Text)), (order++, item));
        }
        foreach (var group in Scan(records, cancellationToken).Where(item => item.Lifecycle == MemoryLifecycle.Duplicate
                     && item.DuplicateOfMemoryId is not null).GroupBy(item => item.DuplicateOfMemoryId!))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!active.TryGetValue(group.Key, out var previous))
                continue;
            var independent = Scan(group, cancellationToken).Where(item => item.Kind == previous.Kind
                    && item.Authority == previous.Authority && item.Verification == MemoryVerification.Unverified
                    && (item.ValidUntilUtc is null || item.ValidUntilUtc > now)
                    && !Blocks(previous with { Evidence = item.Evidence })
                    && !Blocks(item with { DuplicateOfMemoryId = null }))
                .OrderBy(item => item.SubmittedAtUtc).ThenBy(item => item.Id, StringComparer.Ordinal).ToArray();
            if (independent.Length == 0)
                continue;
            AgentMemoryRecord? representative = null;
            var first = int.MaxValue;
            foreach (var item in Scan(independent, cancellationToken))
            {
                if (representatives.TryGetValue((previous.Kind, AgentMemoryFactory.CanonicalText(item.Text)), out var match)
                    && match.Order < first)
                    (first, representative) = match;
            }
            if (representative is null)
            {
                representative = independent[0] with { Lifecycle = MemoryLifecycle.Active, DuplicateOfMemoryId = null };
                representatives.Add((previous.Kind, AgentMemoryFactory.CanonicalText(representative.Text)), (order++, representative));
                yield return representative;
            }
            foreach (var alternative in Scan(independent, cancellationToken).Where(item => item.Id != representative.Id))
                yield return alternative with { DuplicateOfMemoryId = representative.Id };
        }
    }

    public bool IsProtected(string id) => _ids.Contains(id);

    public static bool ConflictsWithOtherFact(
        IReadOnlyList<AgentMemoryRecord> records, AgentMemoryRecord correction, AgentMemoryRecord target,
        CancellationToken cancellationToken = default)
    {
        var otherRecords = Scan(records, cancellationToken).Where(record => record.Id != target.Id
            && (record.Authority != MemoryAuthority.OwnerCorrection || record.FactKey != correction.FactKey))
            .ToArray();
        var otherFacts = new OwnerFactIndex(otherRecords, includeReplays: false, cancellationToken: cancellationToken);
        if (otherFacts.Matches(target) || (correction.Decision?.Disposition != FactDisposition.Forget
            && otherFacts.Matches(correction)))
            return true;

        var proposed = new OwnerFactIndex([correction, target], includeReplays: false, cancellationToken: cancellationToken);
        // The binding-only index already includes every reciprocal predecessor.
        // Agent links, hints and caveats cannot reserve another owner fact.
        foreach (var record in Scan(otherRecords, cancellationToken))
        {
            if (!otherFacts.IsProtected(record.Id))
                continue;
            if (record.Authority == MemoryAuthority.OwnerCorrection)
            {
                if (proposed.Matches(record) || record.Decision is { } decision
                    && proposed._aliases.Overlaps(decision.AliasDigests))
                    return true;
            }
            else if (proposed.Blocks(record.Text, record.Evidence.SourceId, record.Evidence.Locator))
                return true;
        }
        return false;
    }

    public bool IsForgotten(string id) => _forgotten.Contains(id);
    public bool IsHidden(string id) => _hidden.Contains(id) || IsForgotten(id);
    public bool IsHistoricalTarget(string id) => _historical.Contains(id) && !IsHidden(id);

    private static (string Text, string Source, string Locator) Identity(string text, MemoryEvidence evidence) =>
        (AgentMemoryFactory.CanonicalText(text), evidence.SourceId, evidence.Locator);

    public bool Blocks(AgentMemoryRecord record) =>
        record.Authority != MemoryAuthority.OwnerCorrection
        && (record.IsProtectedReplay || Matches(record) || BlocksUncertainty(record)
            || _pendingDuplicates.Count > 0 && !_advisedDuplicates.Contains(record.Id)
                && _pendingDuplicates.Contains(Identity(record.Text, record.Evidence)));

    private bool Matches(AgentMemoryRecord record) =>
        record.FactKey is { } key && _keys.Contains(key)
        || record.RelatedMemoryId is { } target && _ids.Contains(target)
        || record.DuplicateOfMemoryId is { } duplicate && _ids.Contains(duplicate)
        || Blocks(record.Text, record.Evidence.SourceId, record.Evidence.Locator);

    internal bool BlocksUncertainty(AgentMemoryRecord record) =>
        record.Uncertainty is { } uncertainty
        && (MatchesClaim(uncertainty, record.Evidence.SourceId, record.Evidence.Locator)
            || _pendingDuplicates.Count > 0 && _pendingDuplicates.Contains(Identity(uncertainty, record.Evidence)));

    public bool Blocks(string text, string source, string locator) =>
        _sources.Contains((source, locator)) || MatchesClaim(text, source, locator);

    private bool MatchesClaim(string text, string source, string locator) =>
        MatchesText(text)
        || _duplicates.Count > 0 && _duplicates.Contains((AgentMemoryFactory.CanonicalText(text), source, locator));

    public bool Blocks(KnowledgeCandidate candidate) =>
        Blocks(candidate.Text, candidate.SourceId, candidate.SourceRecordId)
        || Blocks(candidate.Text, candidate.SourceId, candidate.EvidenceLink)
        || candidate.EvidenceRecordIds.Any(id => Blocks(candidate.Text, candidate.SourceId, id));

    private bool MatchesText(string text) =>
        _texts.Count > 0 && (_texts.Contains(AgentMemoryFactory.CanonicalText(text))
            || _aliases.Count > 0 && Words().Matches(text.Normalize()).Any(word => _aliases.Contains(AliasDigest(word.Value))));
}
