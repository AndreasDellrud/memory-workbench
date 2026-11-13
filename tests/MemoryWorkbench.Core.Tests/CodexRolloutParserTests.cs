using System.Text;
using MemoryWorkbench.Core;
using Xunit;

namespace MemoryWorkbench.Core.Tests;

public sealed class CodexRolloutParserTests
{
    private readonly CodexRolloutParser _parser = new();

    [Fact]
    public void Parses_only_user_and_agent_messages_with_physical_line_evidence()
    {
        var source = _parser.Parse(ReadFixture("codex-rollout-valid.jsonl"));

        Assert.Equal(CodexRolloutParser.SupportedFormat, source.Format);
        Assert.Equal("thread-current", source.SourceId);
        Assert.Equal("/synthetic/project", source.Project);
        Assert.False(source.Synthetic);
        Assert.Collection(
            source.Records,
            user =>
            {
                Assert.Equal("line-4", user.Id);
                Assert.Equal(4, user.Sequence);
                Assert.Equal("user", user.Actor);
                Assert.Equal("request", user.Kind);
                Assert.Equal("Summarize the latest change.", user.Text);
            },
            agent =>
            {
                Assert.Equal("line-8", agent.Id);
                Assert.Equal(8, agent.Sequence);
                Assert.Equal("assistant", agent.Actor);
                Assert.Equal("claim", agent.Kind);
                Assert.Equal("The latest change is summarized.", agent.Text);
            });
    }

    [Fact]
    public void Uses_session_id_when_id_is_missing_and_accepts_metadata_after_events()
    {
        const string jsonl = """
            {"type":"event_msg","payload":{"type":"user_message","message":"Hello."}}
            {"type":"session_meta","payload":{"session_id":"root-thread","cwd":"/reported/path"}}
            """;

        var source = _parser.Parse(Encoding.UTF8.GetBytes(jsonl));

        Assert.Equal("root-thread", source.SourceId);
        Assert.Equal("/reported/path", source.Project);
        Assert.Equal("line-1", Assert.Single(source.Records).Id);
    }

    [Fact]
    public void Dispatches_jsonl_and_preserves_the_synthetic_json_parser_path()
    {
        var dispatcher = new SourceParserDispatcher();
        var rollout = dispatcher.Parse("rollout.jsonl", ReadFixture("codex-rollout-valid.jsonl"));
        var fixture = dispatcher.Parse("session-example.json", ReadFixture("session-example.json"));

        Assert.Equal(CodexRolloutParser.SupportedFormat, rollout.Format);
        Assert.Equal(SessionFixtureParser.SupportedFormat, fixture.Format);
        Assert.True(fixture.Synthetic);
    }

    [Fact]
    public void Uses_text_after_the_first_codex_user_message_prefix()
    {
        const string jsonl = """
            {"type":"session_meta","payload":{"id":"s","cwd":"/p"}}
            {"type":"event_msg","payload":{"type":"user_message","message":"header ## My request for Codex:  Keep this ## My request for Codex: marker.  "}}
            """;

        var source = _parser.Parse(Encoding.UTF8.GetBytes(jsonl));

        Assert.Equal("Keep this ## My request for Codex: marker.", Assert.Single(source.Records).Text);
    }

    [Fact]
    public void Rejects_malformed_json_with_its_one_based_line_number()
    {
        var exception = Assert.Throws<SourceFormatException>(
            () => _parser.Parse(ReadFixture("codex-rollout-malformed.jsonl")));

        Assert.Contains("Line 3:", exception.Message);
        Assert.Contains("malformed JSON", exception.Message);
    }

    [Fact]
    public void Rejects_missing_or_duplicate_session_metadata()
    {
        const string missingMetadata = "{\"type\":\"unknown\"}\n";
        const string duplicateMetadata = """
            {"type":"session_meta","payload":{"id":"first","cwd":"/project"}}
            {"type":"session_meta","payload":{"id":"second","cwd":"/project"}}
            """;

        var missing = Assert.Throws<SourceFormatException>(() => _parser.Parse(Encoding.UTF8.GetBytes(missingMetadata)));
        var duplicate = Assert.Throws<SourceFormatException>(() => _parser.Parse(Encoding.UTF8.GetBytes(duplicateMetadata)));

        Assert.Contains("exactly one session_meta", missing.Message);
        Assert.Contains("Line 2:", duplicate.Message);
        Assert.Contains("more than one session_meta", duplicate.Message);
    }

    [Theory]
    [InlineData("{\"type\":\"session_meta\",\"payload\":{\"id\":\"s\"}}", "Line 1:")]
    [InlineData("{\"type\":\"event_msg\",\"payload\":{\"type\":\"agent_message\",\"message\":3}}", "Line 2:")]
    public void Rejects_invalid_recognized_payloads_with_line_numbers(string line, string expectedLine)
    {
        var jsonl = line.Contains("\"type\":\"session_meta\"", StringComparison.Ordinal)
            ? line
            : "{\"type\":\"session_meta\",\"payload\":{\"id\":\"s\",\"cwd\":\"/p\"}}\n" + line;

        var exception = Assert.Throws<SourceFormatException>(() => _parser.Parse(Encoding.UTF8.GetBytes(jsonl)));

        Assert.Contains(expectedLine, exception.Message);
    }

    [Fact]
    public void Rejects_unsupported_archived_file_extensions_explicitly()
    {
        var exception = Assert.Throws<SourceFormatException>(
            () => new SourceParserDispatcher().Parse("rollout.txt", []));

        Assert.Contains("Unsupported source file extension", exception.Message);
    }

    [Fact]
    public void Codex_handoff_labels_reported_working_directory_and_absent_pause_as_unknown()
    {
        var source = _parser.Parse(ReadFixture("codex-rollout-valid.jsonl"));
        var candidates = new FixtureCandidateExtractor().Extract(source, "archive-id");
        var handoff = new HandoffComposer().Compose(
            new HandoffSource("archive-id", source.SourceId, source.Project, source.Format, source.Synthetic),
            candidates);

        Assert.Contains("source-reported working directory /synthetic/project", handoff.Scope);
        Assert.Contains("no execution authority", handoff.Scope);
        Assert.Contains("unknown", handoff.OwnerPause.State);
        Assert.Contains("No owner-pause or owner-resume record", handoff.OwnerPause.State);
    }

    private static byte[] ReadFixture(string fileName)
    {
        return File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", fileName));
    }
}
