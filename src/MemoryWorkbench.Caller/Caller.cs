using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using ModelContextProtocol.Client;

namespace MemoryWorkbench.Caller;

internal static class Caller
{
    private static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        if (args is not [("read" or "standalone-read" or "standalone-submit"), var portText]
            || !ushort.TryParse(portText, out var port) || port == 0)
        {
            Console.Error.WriteLine("Usage: MemoryWorkbench.Caller read|standalone-read|standalone-submit PORT");
            return 2;
        }

        using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false })
        {
            BaseAddress = new Uri($"http://127.0.0.1:{port}/")
        };
        if (args[0] == "read")
        {
            var token = Environment.GetEnvironmentVariable("MWB_MCP_TOKEN");
            if (token is not { Length: 64 } || !token.All(char.IsAsciiHexDigit))
            {
                Console.Error.WriteLine("A private MWB_MCP_TOKEN is required for restricted reads.");
                return 2;
            }
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var map = Path.IsPathFullyQualified(home) ? Path.Combine(home, ".memory-workbench", "projects.json") : "";
        using var input = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false, true));
        return await RunAsync(http, new ProjectMap(Environment.CurrentDirectory, map),
            Environment.GetEnvironmentVariable("AGENTOS_MEMORY_SCOPE"), args[0], input, Console.Out, Console.Error);
    }

    public static async Task<int> RunAsync(HttpClient http, ProjectMap map, string? scopeOverride,
        string operation, TextReader input, TextWriter output, TextWriter error)
    {
        string project;
        try
        {
            project = map.Resolve(scopeOverride);
        }
        catch (Exception)
        {
            error.WriteLine("Missing, invalid or ambiguous remote, mapping or override. Ask for the exact project key and set AGENTOS_MEMORY_SCOPE.");
            return 2;
        }

        try
        {
            var submit = operation == "standalone-submit";
            var arguments = submit ? Observation(input.ReadToEnd()) : new Dictionary<string, object?>();
            arguments.Add("project", project);
            arguments.Add("scopeKind", "Project");
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await using var client = await McpClient.CreateAsync(new HttpClientTransport(new HttpClientTransportOptions
            {
                Endpoint = new Uri(http.BaseAddress!, "mcp"),
                TransportMode = HttpTransportMode.StreamableHttp
            }, http), cancellationToken: timeout.Token);
            var result = await client.CallToolAsync(submit ? "submit_memory_observation" : "get_project_context",
                arguments, cancellationToken: timeout.Token);
            if (result.IsError == true || result.StructuredContent is not { } content)
                throw new InvalidDataException();
            output.WriteLine(content.GetRawText());
            return 0;
        }
        catch (Exception)
        {
            error.WriteLine("Invalid input or MCP operation unsuccessful. No fallback attempted.");
            return 1;
        }
    }

    private static Dictionary<string, object?> Observation(string json)
    {
        using var doc = JsonDocument.Parse(json, new() { AllowDuplicateProperties = false });
        var fields = new Dictionary<string, object?>();
        foreach (var field in doc.RootElement.EnumerateObject())
        {
            if (field.Name is not ("submissionId" or "text" or "submittedBy" or "sourceType" or "sourceId"
                or "locator" or "uncertainty" or "validUntilUtc" or "tags"))
                throw new InvalidDataException();
            fields.Add(field.Name, field.Value.Clone());
        }
        return fields;
    }
}
