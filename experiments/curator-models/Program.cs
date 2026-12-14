using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using MemoryWorkbench.Api.Jobs;
using MemoryWorkbench.Core;
using Protocol = MemoryWorkbench.Core.SemanticCuratorProtocol;

const string scope = "Synthetic Orchard";
var data = JsonSerializer.Deserialize<Batch[]>(File.ReadAllText("fixtures.json"))!;
var batch = data[int.Parse(args[1])];
var backfill = batch.Active.Count == 0;
var role = backfill ? MaintenanceRole.TagBackfill : MaintenanceRole.Curator;
var active = batch.Active.Select(pair => Record(pair.Key, pair.Value, MemoryLifecycle.Active))
    .OrderByDescending(x => x.Id, StringComparer.Ordinal).ToArray();
var candidates = batch.Rows.Select(row => Record(row.Id, row.Text,
    !backfill ? MemoryLifecycle.Pending : row.Disputed ? MemoryLifecycle.Disputed : MemoryLifecycle.Active)
    with { Tags = row.Existing ?? [] }).ToArray();
var vocabulary = batch.Vocabulary.Split(' ').Select((tag, i) => new SemanticCuratorTagFrequency(tag, 50 - i)).ToArray();
var prompt = Protocol.BuildPrompt(scope, candidates, active, vocabulary, role);

switch (args[0])
{
    case "prompt":
        Print(new { prompt, schema = JsonDocument.Parse(Protocol.OutputJsonSchema).RootElement });
        break;
    case "parse":
        var raw = Console.In.ReadToEnd();
        var ids = candidates.Where(x => x.Tags.Length == 0).Select(x => x.Id).ToHashSet();
        var tags = backfill ? Protocol.ParseTagResponse(raw, ids, "bench").TagProposals
            : Protocol.ParseTagProposals(raw, ids, "bench");
        IReadOnlyList<SemanticCuratorAssessment> assessments = backfill ? [] :
            Protocol.ParseAssessments(raw, candidates.Select(x => x.Id).ToHashSet(),
                active.Select(x => x.Id).ToHashSet(), "bench");
        Print(new { tags = tags.ToDictionary(x => x.MemoryId, x => x.Tags),
            relations = assessments.ToDictionary(x => x.PendingMemoryId,
                x => new { relation = x.Relation.ToString(), target = x.TargetMemoryId }) });
        break;
    case "invoke" when args[2] is "gpt-6-luna" or "gpt-6.2-sol":
        var home = Environment.GetEnvironmentVariable("CODEX_HOME");
        if (!Path.IsPathFullyQualified(home ?? "")) throw new InvalidOperationException();
        var dir = Directory.CreateTempSubdirectory("bench-");
        try
        {
            var info = new ProcessStartInfo("/usr/bin/codex")
            {
                WorkingDirectory = dir.FullName, UseShellExecute = false,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8
            };
            CodexAdvisorProcess.Configure(info, args[2], Path.Combine(home!, "auth.json"));
            if (info.FileName != "/usr/bin/bwrap") throw new InvalidOperationException();
            var timer = Stopwatch.StartNew();
            using var child = Process.Start(info)!;
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            using var registration = deadline.Token.Register(() => child.Kill(true));
            var stdout = child.StandardOutput.ReadToEndAsync();
            var stderr = child.StandardError.ReadToEndAsync();
            bool sent = true;
            try { await child.StandardInput.WriteAsync(prompt); child.StandardInput.Close(); }
            catch (IOException) { sent = false; }
            await child.WaitForExitAsync();
            var output = await stdout;
            var diagnostic = await stderr;
            timer.Stop();
            var usage = Regex.Match(diagnostic, @"(?im)^tokens used\s+([0-9,]+)\s*$");
            string? error = deadline.IsCancellationRequested ? "timeout" :
                child.ExitCode != 0 ? $"exit {child.ExitCode}" : !sent ? "stdin" :
                output.Length > 262144 ? "overflow" : null;
            Print(new { ms = timer.ElapsedMilliseconds, error, raw = error == null ? output : "",
                tokens = usage.Success ? int.Parse(usage.Groups[1].Value.Replace(",", "")) : (int?)null });
        }
        finally { dir.Delete(true); }
        break;
    default: throw new ArgumentException();
}

static void Print(object value) => Console.WriteLine(JsonSerializer.Serialize(value));

static AgentMemoryRecord Record(string id, string text, MemoryLifecycle state) => new()
{
    Id = id, Text = text, Project = scope, SubmissionId = id, SubmittedBy = "fixture",
    SubmittedAtUtc = new DateTimeOffset(2025, 1, state == MemoryLifecycle.Pending ? 2 : 1, 0, 0, 0, TimeSpan.Zero),
    Authority = MemoryAuthority.AgentObservation, Kind = AgentMemoryKind.Observation,
    Verification = MemoryVerification.Unverified, Lifecycle = state,
    Evidence = new() { SourceType = "test", SourceId = "synthetic", Locator = id }
};

record Batch(string Vocabulary, Dictionary<string,string> Active, Row[] Rows);
record Row(string Id, string Text, string[]? Existing, bool Disputed);

// Linux branch of ProviderRuntime.ResetEnvironment, avoiding unrelated SDK dependencies.
static class ProviderRuntime
{
    internal static void ResetEnvironment(ProcessStartInfo info)
    {
        info.Environment.Clear();
        info.Environment["PATH"] = "/usr/bin:/bin";
    }
}
