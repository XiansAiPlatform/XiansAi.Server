using Features.AgentApi.Endpoints;
using Shared.Repositories;

namespace Tests.UnitTests.Features.AgentApi;

public class HistoryTypeParserTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void TryParse_AbsentOrBlank_ReturnsNullTypes(string? value)
    {
        Assert.True(HistoryTypeParser.TryParse(value, out var types, out var error));
        Assert.Null(types);
        Assert.Null(error);
    }

    [Fact]
    public void TryParse_IsCaseInsensitive_TrimsAndDropsDuplicates()
    {
        Assert.True(HistoryTypeParser.TryParse(" chat ,TOOLCALL,Chat, reasoning,tool", out var types, out _));
        Assert.Equal([MessageType.Chat, MessageType.ToolCall, MessageType.Reasoning, MessageType.Tool], types);
    }

    [Theory]
    [InlineData("Chat,Bogus", "Bogus")]
    [InlineData("Heartbeat", "Heartbeat")]
    [InlineData("File", "File")]
    [InlineData("0", "0")]
    [InlineData("Chat,", "")]
    public void TryParse_UnknownOrNonSelectableType_FailsListingAcceptedTypes(string value, string offending)
    {
        Assert.False(HistoryTypeParser.TryParse(value, out var types, out var error));
        Assert.Null(types);
        Assert.Contains($"'{offending}'", error);
        Assert.EndsWith("Accepted types: Chat, Tool, Reasoning, ToolCall", error);
    }
}
