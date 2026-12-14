using System.Net;
using System.Security.Cryptography;
using System.Text;
using MemoryWorkbench.Core;
using MemoryWorkbench.Persistence;

namespace MemoryWorkbench.Api;

public sealed record CompanionGrant(
    string Caller,
    string Project,
    string[] SourceIds,
    byte[] TokenDigest,
    bool ReadOnlyMcp = false,
    string[]? OwnerScopes = null)
{
    internal IReadOnlyDictionary<string, string[]> InheritedProjects { get; init; }
        = new Dictionary<string, string[]>(StringComparer.Ordinal);

    public bool AllowsScope(string exactScope) =>
        string.Equals(exactScope, Project, StringComparison.Ordinal)
        || OwnerScopes is { Length: > 0 } && OwnerScopes.Contains(exactScope, StringComparer.Ordinal);

    public bool Allows(AgentMemoryRecord memory) =>
        Allows(memory, memory.Project);

    public bool Allows(AgentMemoryRecord memory, string exactScope) =>
        AllowsScope(exactScope)
        && string.Equals(memory.Project, exactScope, StringComparison.Ordinal)
        && SourceIds.Contains(memory.Evidence.SourceId, StringComparer.Ordinal);
}

/// <summary>Local companion credentials confer memory access, never owner or execution authority.</summary>
public sealed class CompanionAccess
{
    public const string ContractVersion = "memory-workbench-companion-v1";
    public const int MaximumContextRecords = 100;
    public const int MaximumContextBytes = 256 * 1024;
    public const long MaximumRequestBytes = 64 * 1024;
    private static readonly object GrantKey = new();
    private readonly CompanionGrant[] _grants;
    public bool Restricted { get; }

    public CompanionAccess(IConfiguration configuration)
    {
        var section = configuration.GetSection("CompanionAccess");
        if (!section.Exists())
        {
            _grants = [];
            return;
        }

        // A present but misspelled/incomplete configuration must not silently open the service.
        if (section["Mode"] != "Restricted")
        {
            throw new InvalidOperationException("CompanionAccess requires Mode=Restricted; remove the section for unprotected standalone development.");
        }

        Restricted = true;
        _grants = section.GetSection("Grants").GetChildren().Select(ParseGrant).ToArray();
        if (_grants.Length == 0
            || _grants.Select(grant => Convert.ToHexString(grant.TokenDigest)).Distinct().Count() != _grants.Length)
        {
            throw new InvalidOperationException("Restricted companion access requires distinct credential digests and at least one grant.");
        }
    }

    public static CompanionGrant? Grant(HttpContext context) =>
        context.Items.TryGetValue(GrantKey, out var value) ? (CompanionGrant)value! : null;

    public async Task InvokeAsync(HttpContext context, RequestDelegate next)
    {
        if (!Restricted)
        {
            await next(context);
            return;
        }

        context.Response.Headers.CacheControl = "no-store";
        context.Response.Headers["Memory-Workbench-Contract"] = ContractVersion;
        var bodyLimit = context.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>();
        if (bodyLimit is { IsReadOnly: false } && (bodyLimit.MaxRequestBodySize is null || bodyLimit.MaxRequestBodySize > MaximumRequestBytes))
        {
            bodyLimit.MaxRequestBodySize = MaximumRequestBytes;
        }
        if (context.Request.ContentLength > MaximumRequestBytes)
        {
            context.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
            return;
        }
        var address = context.Connection.RemoteIpAddress;
        if (address is null || !IPAddress.IsLoopback(address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        if (context.Request.Path == "/health" && HttpMethods.IsGet(context.Request.Method))
        {
            await next(context);
            return;
        }

        var authorization = context.Request.Headers.Authorization;
        var value = authorization.Count == 1 ? authorization[0] : null;
        var token = value is not null && value.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
            ? value[7..] : null;
        CompanionGrant? grant = null;
        if (token is { Length: 64 } && token.All(Uri.IsHexDigit))
        {
            var digest = SHA256.HashData(Encoding.UTF8.GetBytes(token));
            grant = _grants.FirstOrDefault(candidate => CryptographicOperations.FixedTimeEquals(candidate.TokenDigest, digest));
        }

        if (grant is null)
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            context.Response.Headers.WWWAuthenticate = "Bearer";
            return;
        }

        var isPost = HttpMethods.IsPost(context.Request.Method);
        var mcpRequest = context.Request.Path == "/mcp" && isPost;
        var submissionRequest = context.Request.Path == "/api/memory/submissions" && isPost;
        var discussionRequest = isPost && (context.Request.Path == DiscussionEndpoints.RecallPath
            || context.Request.Path == DiscussionEndpoints.RevisionsPath);
        if (mcpRequest && !grant.ReadOnlyMcp)
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        // Closed route allowlist precedes static files, diagnostics and admin handlers.
        if (!(context.Request.Path == "/api/context" && HttpMethods.IsGet(context.Request.Method))
            && !submissionRequest
            && !discussionRequest
            && !mcpRequest)
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        if (context.Request.Path == "/api/context"
            && !ContextLookup.HasValidQueryKeys(context.Request.Query)
            || (submissionRequest || discussionRequest || mcpRequest) && context.Request.Query.Count != 0)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        context.Items[GrantKey] = grant;
        await next(context);
    }

    public static bool AllowsContext(
        CompanionGrant grant,
        IReadOnlyList<KnowledgeCandidate> candidates,
        IReadOnlyList<AgentMemoryRecord> memories) =>
        AllowsContext(grant, grant.Project, candidates, memories);

    public static bool AllowsContext(
        CompanionGrant grant,
        string exactScope,
        IReadOnlyList<KnowledgeCandidate> candidates,
        IReadOnlyList<AgentMemoryRecord> memories)
    {
        if (!grant.AllowsScope(exactScope))
        {
            return false;
        }

        var candidateIds = candidates.Select(candidate => candidate.Id).ToHashSet(StringComparer.Ordinal);
        var memoryIds = memories.Select(memory => memory.Id).ToHashSet(StringComparer.Ordinal);
        return candidates.All(candidate => string.Equals(candidate.Project, exactScope, StringComparison.Ordinal)
            && grant.SourceIds.Contains(candidate.SourceId, StringComparer.Ordinal))
            && candidates.All(candidate => candidate.SupersedesCandidateIds.Concat(candidate.SupersededByCandidateIds).All(candidateIds.Contains))
            && memories.All(memory => grant.Allows(memory, exactScope))
            && memories.All(memory => References(memory).All(memoryIds.Contains));
    }

    public static Task<bool> AllowsMemoryAsync(
        CompanionGrant grant,
        AgentMemoryRecord memory,
        AgentMemoryRepository repository,
        CancellationToken cancellationToken) =>
        AllowsMemoryAsync(grant, memory.Project, memory, repository, cancellationToken);

    public static async Task<bool> AllowsMemoryAsync(
        CompanionGrant grant,
        string exactScope,
        AgentMemoryRecord memory,
        AgentMemoryRepository repository,
        CancellationToken cancellationToken)
    {
        var pending = new Queue<AgentMemoryRecord>();
        var visited = new HashSet<string>(StringComparer.Ordinal);
        pending.Enqueue(memory);
        while (pending.TryDequeue(out var current))
        {
            if (!visited.Add(current.Id))
            {
                continue;
            }

            if (visited.Count > 1000 || !grant.Allows(current, exactScope))
            {
                return false;
            }

            foreach (var id in References(current))
            {
                var related = await repository.GetAsync(id, cancellationToken);
                if (related is null)
                {
                    return false;
                }

                pending.Enqueue(related);
            }
        }

        return true;
    }

    private static IEnumerable<string> References(AgentMemoryRecord memory) =>
        new[] { memory.RelatedMemoryId, memory.DuplicateOfMemoryId, memory.SupersededByMemoryId }.OfType<string>();

    public static async Task<bool> AllowsSubmissionAsync(
        CompanionGrant grant,
        AgentMemorySubmission submission,
        AgentMemoryRepository repository,
        CancellationToken cancellationToken)
    {
        if (submission.Project is null
            || !grant.AllowsScope(submission.Project)
            || submission.SubmittedBy != grant.Caller
            || submission.Evidence is null
            || !grant.SourceIds.Contains(submission.Evidence.SourceId, StringComparer.Ordinal))
        {
            return false;
        }

        var existing = await repository.GetAsync(
            AgentMemoryFactory.MemoryId(submission.Project, submission.SubmissionId), cancellationToken);
        if (existing is not null && (existing.SubmittedBy != grant.Caller
            || !await AllowsMemoryAsync(grant, submission.Project, existing, repository, cancellationToken)))
        {
            return false;
        }

        if (submission.RelatedMemoryId is not null)
        {
            var target = await repository.GetAsync(submission.RelatedMemoryId.Trim(), cancellationToken);
            if (target is null || !await AllowsMemoryAsync(grant, submission.Project, target, repository, cancellationToken))
            {
                return false;
            }
        }

        return true;
    }

    private static CompanionGrant ParseGrant(IConfigurationSection section)
    {
        var caller = section["Caller"];
        var project = section["Project"];
        var hash = section["TokenSha256"];
        var sources = section.GetSection("SourceIds").GetChildren().Select(child => child.Value ?? "").ToArray();
        if (!ExactValue(caller) || !ExactValue(project)
            || !MemoryScope.TryParse(project, null, out _, out _)
            || sources.Length == 0 || sources.Any(source => !ExactValue(source))
            || hash is not { Length: 64 } || !hash.All(Uri.IsHexDigit))
        {
            throw new InvalidOperationException("Each companion grant requires an exact caller, valid project or owner/personal scope, source IDs and SHA-256 credential digest.");
        }

        var ownerScopesSection = section.GetSection("OwnerScopes");
        if (!string.IsNullOrEmpty(ownerScopesSection.Value))
        {
            throw new InvalidOperationException("Companion grant OwnerScopes must be an array of exact owner/personal scopes when present.");
        }

        var ownerScopes = ownerScopesSection.GetChildren().Select(child => child.Value ?? "").ToArray();
        foreach (var ownerScope in ownerScopes)
        {
            if (!ExactValue(ownerScope) || !MemoryScope.TryParse(ownerScope, MemoryScopeKind.Owner, out _, out _))
            {
                throw new InvalidOperationException("Each companion grant owner scope must be an exact 'personal' or 'owner:<exact-owner-id>' scope.");
            }
        }

        if (ownerScopes.Distinct(StringComparer.Ordinal).Count() != ownerScopes.Length
            || ownerScopes.Contains(project!, StringComparer.Ordinal))
        {
            throw new InvalidOperationException("Companion grant owner scopes must be distinct and must not duplicate the grant's primary scope.");
        }

        var optIn = section["ReadOnlyMcp"];
        var readOnlyMcp = false;
        if (section.GetSection("ReadOnlyMcp").GetChildren().Any()
            || optIn is not null && !bool.TryParse(optIn, out readOnlyMcp))
            throw new InvalidOperationException("Companion grant ReadOnlyMcp must be true or false when present.");
        return new CompanionGrant(
            caller!,
            project!,
            sources,
            Convert.FromHexString(hash),
            readOnlyMcp,
            ownerScopes.Length == 0 ? null : ownerScopes)
        {
            InheritedProjects = ParseInheritedProjects(section, project!)
        };
    }

    private static Dictionary<string, string[]> ParseInheritedProjects(IConfigurationSection grant, string primary)
    {
        var projects = new Dictionary<string, string[]>(StringComparer.Ordinal);
        foreach (var entry in ScopeHierarchy.Entries(grant.GetSection("InheritedProjects")))
        {
            var project = ScopeHierarchy.Project(entry.GetSection("Project"));
            var sources = ScopeHierarchy.Entries(entry.GetSection("SourceIds")).Select(source =>
            {
                if (!ExactValue(source.Value) || source.GetChildren().Any())
                    throw new InvalidOperationException("Inherited project source IDs must be exact.");
                return source.Value!;
            }).ToArray();
            if (!string.IsNullOrEmpty(entry.Value) || entry.GetChildren().Count() != 2
                || MemoryScope.Classify(primary) != MemoryScopeKind.Project || project == primary
                || sources.Length == 0 || !projects.TryAdd(project, sources))
                throw new InvalidOperationException("Inherited projects require distinct project keys and explicit source IDs.");
        }
        return projects;
    }

    private static bool ExactValue(string? value) => !string.IsNullOrWhiteSpace(value) && value == value.Trim();
}
