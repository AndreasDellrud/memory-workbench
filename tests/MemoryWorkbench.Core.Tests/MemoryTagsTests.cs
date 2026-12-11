using MemoryWorkbench.Core;
using Xunit;

namespace MemoryWorkbench.Core.Tests;

public sealed class MemoryTagsTests
{
    [Fact]
    public void Normalizes_deduplicates_and_sorts_tags_ordinally()
    {
        var normalized = MemoryTags.Normalize(["Zebra", " ops ", "OPS", "10.40_0-20", "a"]);

        Assert.Equal(new[] { "10.40_0-20", "a", "ops", "zebra" }, normalized);
        Assert.Equal(normalized, MemoryTags.Normalize(normalized));
        Assert.Equal(normalized, MemoryTags.Normalize(["ops", "a", "10.40_0-20", "zebra"]));
    }

    [Fact]
    public void Omitted_and_empty_optional_tags_are_valid_but_required_tags_cannot_be_empty()
    {
        Assert.Empty(MemoryTags.Normalize(null));
        Assert.Empty(MemoryTags.Normalize([]));
        Assert.Throws<ArgumentException>("tags", () => MemoryTags.Normalize(null, requireTag: true));
        Assert.Throws<ArgumentException>("tags", () => MemoryTags.Normalize([], requireTag: true));
        Assert.Equal(new[] { "0" }, MemoryTags.Normalize(["0"], requireTag: true));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData(".leading")]
    [InlineData("_leading")]
    [InlineData("-leading")]
    [InlineData("two words")]
    [InlineData("line\nbreak")]
    [InlineData("tag/name")]
    [InlineData("tag:name")]
    [InlineData("för")]
    public void Rejects_values_outside_the_slug_grammar(string? tag)
    {
        Assert.Throws<ArgumentException>("tags", () => MemoryTags.Normalize([tag!]));
    }

    [Fact]
    public void Enforces_slug_length_after_trimming()
    {
        var tag = new string('a', 31) + "-";
        Assert.Equal(new[] { tag }, MemoryTags.Normalize([" " + tag.ToUpperInvariant() + " "]));
        Assert.Throws<ArgumentException>("tags", () => MemoryTags.Normalize([tag + "a"]));
    }

    [Fact]
    public void Enforces_the_raw_tag_count_before_deduplication()
    {
        Assert.Equal(5, MemoryTags.Normalize(["a", "b", "c", "d", "e"]).Length);
        Assert.Equal(new[] { "a" }, MemoryTags.Normalize(["a", "a", "a", "a", "a"]));
        Assert.Throws<ArgumentException>("tags", () => MemoryTags.Normalize(["a", "a", "a", "a", "a", "a"]));
    }
}
