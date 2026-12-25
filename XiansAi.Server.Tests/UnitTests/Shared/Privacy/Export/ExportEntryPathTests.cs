using Shared.Services.Privacy.Export;
using Xunit;

namespace Tests.UnitTests.Shared.Privacy.Export;

public class ExportEntryPathTests
{
    [Theory]
    [InlineData("manifest.json")]
    [InlineData("conversations/conversation_thread/0001.json")]
    [InlineData("a-b_c.d/E9")]
    [InlineData(".hidden")]
    [InlineData("CONSOLE.json")]
    [InlineData("COM10")]
    public void Valid_paths_are_accepted(string path)
    {
        Assert.True(ExportEntryPath.TryValidate(path, out var reason));
        Assert.Equal(string.Empty, reason);
        ExportEntryPath.Validate(path);
    }

    [Theory]
    [InlineData(null, "empty")]
    [InlineData("", "empty")]
    [InlineData("/a.json", "segment is empty")]
    [InlineData("a/", "segment is empty")]
    [InlineData("a//b", "segment is empty")]
    [InlineData(".", "only of dots")]
    [InlineData("..", "only of dots")]
    [InlineData("a/../b", "only of dots")]
    [InlineData("...", "only of dots")]
    [InlineData("a\\b", "character")]
    [InlineData("C:/a", "character")]
    [InlineData("a b", "character")]
    [InlineData("tenant:agent", "character")]
    [InlineData("caf\u00e9", "character")]
    [InlineData("CON", "device name")]
    [InlineData("con.json", "device name")]
    [InlineData("folder/LPT1.txt", "device name")]
    [InlineData("nul", "device name")]
    public void Invalid_paths_are_rejected_with_the_broken_rule(string? path, string expectedReason)
    {
        Assert.False(ExportEntryPath.TryValidate(path, out var reason));
        Assert.Contains(expectedReason, reason);
    }

    [Fact]
    public void Segments_longer_than_the_limit_are_rejected()
    {
        var atLimit = new string('a', ExportEntryPath.MaxSegmentLength);
        Assert.True(ExportEntryPath.TryValidate(atLimit, out _));

        Assert.False(ExportEntryPath.TryValidate(atLimit + "a", out var reason));
        Assert.Contains("segment is longer", reason);
    }

    [Fact]
    public void Paths_longer_than_the_limit_are_rejected()
    {
        // Three segments of 85 characters plus two slashes = 257.
        var segment = new string('a', 85);
        var path = $"{segment}/{segment}/{segment}";
        Assert.True(path.Length > ExportEntryPath.MaxPathLength);

        Assert.False(ExportEntryPath.TryValidate(path, out var reason));
        Assert.Contains("path is longer", reason);
    }

    [Fact]
    public void Validate_message_names_the_rule_but_not_the_path()
    {
        var exception = Assert.Throws<ArgumentException>(() => ExportEntryPath.Validate("alice@example.com"));

        Assert.Contains("character", exception.Message);
        Assert.DoesNotContain("alice", exception.Message);
    }

    [Theory]
    [InlineData("conversations")]
    [InlineData("0001.json")]
    [InlineData("tenant-1")]
    public void ToSegment_returns_valid_values_unchanged(string value)
    {
        Assert.Equal(value, ExportEntryPath.ToSegment(value));
    }

    [Theory]
    [InlineData("tenant:agent:flow")]
    [InlineData("alice@example.com")]
    [InlineData("google|9")]
    [InlineData("..")]
    [InlineData("CON")]
    [InlineData("a/b\\c")]
    [InlineData("")]
    [InlineData("caf\u00e9")]
    public void ToSegment_makes_any_value_a_valid_segment(string value)
    {
        var segment = ExportEntryPath.ToSegment(value);

        Assert.True(ExportEntryPath.IsValidSegment(segment), $"'{segment}' is not valid");
        Assert.Matches("-[0-9a-f]{8}$", segment);
    }

    [Fact]
    public void ToSegment_replaces_invalid_characters_and_keeps_the_rest()
    {
        Assert.StartsWith("tenant_agent_flow-", ExportEntryPath.ToSegment("tenant:agent:flow"));
    }

    [Fact]
    public void ToSegment_gives_different_names_to_values_that_clean_up_the_same()
    {
        var colon = ExportEntryPath.ToSegment("a:b");
        var pipe = ExportEntryPath.ToSegment("a|b");

        Assert.StartsWith("a_b-", colon);
        Assert.StartsWith("a_b-", pipe);
        Assert.NotEqual(colon, pipe);
    }

    [Fact]
    public void ToSegment_is_stable()
    {
        Assert.Equal(ExportEntryPath.ToSegment("tenant:agent"), ExportEntryPath.ToSegment("tenant:agent"));
    }

    [Fact]
    public void ToSegment_shortens_long_values_to_the_segment_limit()
    {
        var segment = ExportEntryPath.ToSegment(new string(':', 500));

        Assert.True(segment.Length <= ExportEntryPath.MaxSegmentLength);
        Assert.True(ExportEntryPath.IsValidSegment(segment));
    }

    [Fact]
    public void ToSegment_rejects_null()
    {
        Assert.Throws<ArgumentNullException>(() => ExportEntryPath.ToSegment(null!));
    }
}
