using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using MemoryWorkbench.Core;
using MemoryWorkbench.Persistence;

namespace MemoryWorkbench.Api;

internal static class OwnerCorrectionEndpoints
{
    internal static void MapOwnerCorrection(this WebApplication app)
    {
        app.MapPost("/api/operator/memory/correction", ApplyAsync)
            .AddEndpointFilter(MemoryScopeManagementEndpoints.ValidateLocalOperatorAsync)
            .AddEndpointFilter(async (invocation, next) =>
            {
                var context = invocation.HttpContext;
                var configured = context.RequestServices.GetRequiredService<IConfiguration>()["OwnerCorrection:TokenSha256"];
                var token = context.Request.Headers["X-MWB-Owner"].ToString();
                if (configured is not { Length: 64 } || !configured.All(Uri.IsHexDigit)
                    || token.Length != 64 || !token.All(Uri.IsHexDigit)
                    || !CryptographicOperations.FixedTimeEquals(Convert.FromHexString(configured),
                        SHA256.HashData(Encoding.ASCII.GetBytes(token))))
                    return Results.StatusCode(StatusCodes.Status403Forbidden);
                return await next(invocation);
            });
    }

    private static async Task<IResult> ApplyAsync(
        HttpRequest request, AgentMemoryRepository repository, CancellationToken cancellationToken)
    {
        if (!request.HasJsonContentType())
            return Results.BadRequest();
        try
        {
            var input = await request.ReadFromJsonAsync<CorrectionRequest>(cancellationToken);
            var correction = (input ?? throw new ArgumentException("Correction required.")).ToCorrection();
            var stored = await repository.ApplyOwnerCorrectionAsync(correction, DateTimeOffset.UtcNow, cancellationToken);
            // Reconstruct the original receipt even after a later supersession.
            var original = stored with
            {
                Lifecycle = correction.Decision!.Disposition == FactDisposition.Forget
                    ? MemoryLifecycle.Excluded : MemoryLifecycle.Active,
                SupersededByMemoryId = null,
                PriorDisposition = null,
                EffectiveUntilUtc = null,
                LastVerifierRunId = null,
                LastCuratorRunId = null
            };
            return Results.Ok(new OwnerFactReceipt(stored.Id, OwnerFactIndex.Revision(original), stored.SubmittedAtUtc));
        }
        catch (JsonException)
        {
            return Results.BadRequest(new { error = "Invalid correction." });
        }
        catch (ArgumentException)
        {
            return Results.BadRequest(new { error = "Invalid correction." });
        }
        catch (MemoryNotFoundException)
        {
            return Results.NotFound(new { error = "unknown" });
        }
        catch (ForgottenMemoryException)
        {
            return Results.Json(new { error = "forgotten" }, statusCode: StatusCodes.Status410Gone);
        }
        catch (MemoryScopeConflictException)
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }
        catch (StaleMemoryCorrectionException)
        {
            return Results.Conflict(new { error = "stale" });
        }
        catch (MemorySubmissionConflictException)
        {
            return Results.Conflict(new { error = "submission-conflict" });
        }
    }

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed record CorrectionRequest(
        string Project, string ScopeKind, string SubmissionId, string TargetMemoryId,
        string ExpectedRevision, string FactKey, string[] Aliases, string Disposition,
        DateTimeOffset EffectiveAtUtc, string? Text, string Reason, MemoryEvidence Evidence)
    {
        private static bool InvalidField(string? value) =>
            string.IsNullOrWhiteSpace(value) || value != value.Trim() || value.Any(char.IsControl);

        internal OwnerMemoryCorrection ToCorrection()
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(ScopeKind);
            var scope = MemoryScope.ParseExact(Project, MemoryScope.ParseOptionalKind(ScopeKind));
            if (scope.Key.Any(char.IsControl) || string.IsNullOrWhiteSpace(SubmissionId)
                || SubmissionId.Length > 128 || SubmissionId.Trim() != SubmissionId
                || SubmissionId.Any(char.IsControl) || string.IsNullOrWhiteSpace(TargetMemoryId)
                || TargetMemoryId != TargetMemoryId.Trim()
                || ExpectedRevision is not { Length: 64 } || !ExpectedRevision.All(Uri.IsHexDigit)
                || !Enum.TryParse<FactDisposition>(Disposition, out var disposition)
                || !Enum.IsDefined(disposition) || disposition.ToString() != Disposition
                || EffectiveAtUtc == default || EffectiveAtUtc.Offset != TimeSpan.Zero
                || Aliases is not { Length: > 0 and <= 16 }
                || Aliases.Any(alias => alias is not { Length: > 0 and <= 64 } || !OwnerFactIndex.IsWord(alias))
                || Aliases.Select(OwnerFactIndex.AliasDigest).Distinct(StringComparer.Ordinal).Count() != Aliases.Length
                || string.IsNullOrWhiteSpace(FactKey) || MemoryTags.Normalize([FactKey], true).Single() != FactKey
                || string.IsNullOrWhiteSpace(Reason) || Reason.Length > 1000
                || (disposition == FactDisposition.Forget ? Text is not null : string.IsNullOrWhiteSpace(Text))
                || Text?.Length > 4096 || Evidence is null
                || InvalidField(Evidence.SourceType) || InvalidField(Evidence.SourceId) || InvalidField(Evidence.Locator)
                || Reason.Any(char.IsControl) || Text?.Any(char.IsControl) == true
                || TargetMemoryId.Any(char.IsControl) || TargetMemoryId.Length > 128
                || Evidence.SourceType is not { Length: > 0 and <= 128 }
                || Evidence.SourceId is not { Length: > 0 and <= 512 }
                || Evidence.Locator is not { Length: > 0 and <= 2048 }
                || Evidence.Sha256 is { } sha && (sha.Length != 64 || !sha.All(Uri.IsHexDigit)))
                throw new ArgumentException("Invalid correction fields.");

            return new OwnerMemoryCorrection(SubmissionId, TargetMemoryId, scope.Key, Text ?? "[withdrawn]",
                "local-owner", Reason, Evidence)
            {
                Decision = new OwnerFactDecision(FactKey, disposition, EffectiveAtUtc, ExpectedRevision,
                    OwnerFactIndex.Digest(JsonSerializer.Serialize(this)), Aliases.Select(OwnerFactIndex.AliasDigest).ToArray())
            };
        }
    }
}
