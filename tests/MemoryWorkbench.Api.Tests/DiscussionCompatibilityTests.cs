using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Xunit;

namespace MemoryWorkbench.Api.Tests;

public sealed partial class CompanionAccessTests
{
    [Fact]
    public async Task Discussion_writes_reject_fields_the_companion_cannot_read()
    {
        await using var app = new CompanionApp();
        using var client = AuthorizedClient(app);
        var valid = SyntheticDiscussion(app.Project);
        RevisionRequest[] invalid =
        [
            valid with { ThreadId = new string('x', 257) },
            valid with { Locator = new string('x', 513) },
            valid with { SourceId = new string('x', 513) },
            valid with { Summary = "test\u202esummary" },
            valid with { Summary = "test\u0007summary" },
            valid with { Summary = string.Concat(Enumerable.Repeat("😀", 601)) }
        ];
        foreach (var request in invalid)
        {
            using var response = await client.PostAsJsonAsync(DiscussionRevisionsPath, request, Json);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        }
    }

    [PostgreSqlFact]
    public async Task Discussion_recall_fits_the_consumer_byte_budget_with_unicode_provenance()
    {
        await using var app = new CompanionApp();
        using var client = AuthorizedClient(app);
        var request = SyntheticDiscussion(app.Project) with
        {
            Locator = new string('\uE000', 512),
            Summary = "transport\n" + new string('\uE000', 1190)
        };
        for (var i = 1; i <= 3; i++)
        {
            await SubmitDiscussion(client, request with
            {
                ThreadId = new string('\uE000', 255) + i,
                SubmissionId = "unicode-" + i
            });
        }
        using var response = await client.PostAsJsonAsync(DiscussionRecallPath, new RecallRequest(app.Project, "transport", 3), Json);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var bytes = await response.Content.ReadAsByteArrayAsync();
        Assert.InRange(bytes.Length, 1, 32 * 1024);
        using var document = JsonDocument.Parse(bytes);
        var items = document.RootElement.GetProperty("items").EnumerateArray().ToArray();
        Assert.InRange(items.Length, 1, 3);
        Assert.All(items, item => Assert.Equal(request.Summary, item.GetProperty("summary").GetString()));
    }
}
