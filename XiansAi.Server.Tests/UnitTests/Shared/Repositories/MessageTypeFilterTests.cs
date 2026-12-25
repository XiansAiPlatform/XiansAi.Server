using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.Driver;
using Shared.Repositories;

namespace Tests.UnitTests.Shared.Repositories;

public class MessageTypeFilterTests
{
    private static BsonDocument Render(FilterDefinition<ConversationMessage> filter) =>
        filter.Render(new RenderArgs<ConversationMessage>(
            BsonSerializer.LookupSerializer<ConversationMessage>(), BsonSerializer.SerializerRegistry));

    [Fact]
    public void Build_WithoutTypes_HidesOnlyToolCall()
    {
        Assert.Equal(
            BsonDocument.Parse("{ message_type: { $ne: 'ToolCall' } }"),
            Render(MessageTypeFilter.Build(null)));
    }

    [Fact]
    public void Build_WithOneType_MatchesItExactly()
    {
        Assert.Equal(
            BsonDocument.Parse("{ message_type: 'Chat' }"),
            Render(MessageTypeFilter.Build(MessageTypeFilter.ChatOnly)));
    }

    [Fact]
    public void Build_WithSeveralTypes_MatchesAnyOfThem()
    {
        Assert.Equal(
            BsonDocument.Parse("{ message_type: { $in: ['Chat', 'ToolCall'] } }"),
            Render(MessageTypeFilter.Build([MessageType.Chat, MessageType.ToolCall])));
    }
}
