using System.Text;
using System.Text.Json;

// Portable stand-in for the Windows CLI. Only synthetic tests supply these scopes.
Console.InputEncoding = Encoding.UTF8;
Console.OutputEncoding = new UTF8Encoding(false);
Console.Out.NewLine = "\r\n";
var prompt = Console.In.ReadToEnd();
string[] required = ["--output-format=json", "--available-tools=ask_user", "--no-ask-user", "--no-bash-env",
    "--disable-builtin-mcps", "--no-custom-instructions", "--no-auto-update", "--sync-session=off",
    "--log-level=none", "--silent", "--stream=off"];
if (!prompt.Contains("Ångström 界", StringComparison.Ordinal)
    || !args.Order().SequenceEqual(required.Order())
    || Environment.GetEnvironmentVariable("MEMORY_WORKBENCH_TEST_DATABASE") is not null
    || Environment.GetEnvironmentVariable("COPILOT_HOME") != Environment.CurrentDirectory)
    return 2;

bool Scenario(string name) => prompt.Contains($"exact scope 'Fixture/{name}'", StringComparison.Ordinal);
if (Scenario("timeout"))
    Thread.Sleep(TimeSpan.FromMinutes(1));
if (Scenario("failure"))
{
    Console.Error.WriteLine("synthetic-secret");
    return 1;
}

var proposals = prompt.Split('\n').Where(line => line.StartsWith("- id=", StringComparison.Ordinal))
    .Select((line, index) => new
    {
        memoryId = Scenario("rejected") ? "unknown" : line.Split(' ')[1][3..],
        tags = new[] { $"fixture-{index}" },
        rationale = "synthetic-secret Ångström 界"
    }).ToArray();
var utf8 = new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
var payload = JsonSerializer.Serialize(new { assessments = Array.Empty<object>(), tagProposals = proposals }, utf8);
void Emit(string type, string content) => Console.WriteLine(JsonSerializer.Serialize(new { type, data = new { content } }, utf8));

Emit("assistant.message_delta", payload);
if (!Scenario("missing"))
{
    Emit("assistant.message", "Preparing suggestions");
    Emit("assistant.message", Scenario("invalid") ? "{\"tagProposals\": ["
        : Scenario("wrong-shape") ? "{\"tagProposals\":null}"
        : Scenario("empty") ? "{\"tagProposals\":[]}"
        : payload);
}
if (Scenario("partial"))
    Emit("assistant.message_delta", "unfinished");
if (Scenario("truncated"))
    Console.WriteLine("""{"type":"assistant.message","data":{"content":""");
else
    Emit("session.shutdown", payload);
return 0;
