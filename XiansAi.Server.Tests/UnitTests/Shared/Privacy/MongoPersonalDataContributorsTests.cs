using Features.Shared.Configuration;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;
using Moq;
using Shared.Data;
using Shared.Data.Models;
using Shared.Providers;
using Shared.Services.Privacy;
using Shared.Services.Privacy.Export;
using Tests.TestUtils;
using Xunit;

namespace Tests.UnitTests.Shared.Privacy;

/// <summary>DB-level tests for exporting and erasing the MongoDB data areas.</summary>
public class MongoPersonalDataContributorsTests : IClassFixture<MongoDbFixture>
{
    /// <summary>Areas whose collections are all deleted by erasure.</summary>
    private static readonly string[] DeleteAreas =
        ["conversations", "contacts", "invitations", "documents", "activity-and-logs", "credentials"];

    private readonly IMongoDatabase _database;
    private readonly Mock<IPrivacyFieldDecryptor> _decryptor = new();
    private readonly Mock<ISecretStoreProvider> _secretStore = new();

    public MongoPersonalDataContributorsTests(MongoDbFixture fixture)
    {
        _database = fixture.Database;
        _decryptor.Setup(x => x.DecryptMessageText(It.IsAny<string>())).Returns<string>(text => $"plain:{text}");
    }

    public static TheoryData<string> AreaNames() => new(MongoPersonalDataSources.Areas.Select(area => area.Name));

    public static TheoryData<string> DeleteAreaNames() => new(DeleteAreas);

    [Fact]
    public void Every_area_and_collection_has_rules()
    {
        Assert.Equal(
            MongoPersonalDataSources.Areas.Select(area => area.Name).Order(StringComparer.Ordinal),
            MongoPersonalDataContributors.Rules.Keys.Order(StringComparer.Ordinal));

        foreach (var area in MongoPersonalDataSources.Areas)
        {
            Assert.Equal(
                area.Collections.Select(collection => collection.Name).Order(StringComparer.Ordinal),
                MongoPersonalDataContributors.Rules[area.Name].Keys.Order(StringComparer.Ordinal));
        }
    }

    [Fact]
    public void Names_are_valid_export_folders_and_the_account_runs_last()
    {
        var orders = MongoPersonalDataSources.Areas.ToDictionary(area => area.Name, MongoPersonalDataContributors.OrderOf);

        Assert.All(MongoPersonalDataSources.Areas, area =>
        {
            Assert.True(ExportEntryPath.IsValidSegment(area.Name));
            Assert.All(area.Collections, collection => Assert.True(ExportEntryPath.IsValidSegment(collection.Name)));
        });
        Assert.Equal(orders.Count, orders.Values.Distinct().Count());
        Assert.Equal(orders.Values.Max(), orders["account"]);
        Assert.Equal(orders.Values.Min(), orders["conversations"]);
    }

    [Fact]
    public void Every_area_is_registered_as_a_contributor()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Privacy:Enabled"] = "true",
                ["Privacy:PseudonymKey"] = "contributor-tests-key-0123456789abcdef"
            })
            .Build();
        var services = new ServiceCollection();

        services.AddPrivacyServices(configuration);

        Assert.Equal(
            MongoPersonalDataSources.Areas.Count,
            services.Count(descriptor => descriptor.ServiceType == typeof(IPersonalDataContributor)));
    }

    [Theory]
    [MemberData(nameof(AreaNames))]
    public async Task Export_writes_only_the_persons_records(string area)
    {
        var tenant = TestPerson.NewTenant();
        var person = TestPerson.New();
        await MongoPersonalDataSourcesTests.Seeds[area](_database, person, tenant);
        // The tenants collection allows one record per tenant, so the other person's ownership records use another tenant.
        await MongoPersonalDataSourcesTests.Seeds[area](
            _database, TestPerson.New(), area == "ownership" ? TestPerson.NewTenant() : tenant);

        var writer = new RecordingWriter();
        await Contributor(area).ExportAsync(person.Subject(tenant), Scope(tenant), writer, default);

        var expected = Area(area).Collections
            .Where(collection => !MongoPersonalDataSourcesTests.PlatformCollections.Contains(collection.Name))
            .Select(collection => $"{collection.Name}/0001.json");
        Assert.Equal(expected, writer.Entries.Keys);
        Assert.All(writer.Entries.Values, documents => Assert.Single(documents));
    }

    [Fact]
    public async Task Export_writes_nothing_for_another_tenant()
    {
        var inScope = TestPerson.NewTenant();
        var person = TestPerson.New();
        await MongoPersonalDataSourcesTests.Seeds["contacts"](_database, person, TestPerson.NewTenant());

        var writer = new RecordingWriter();
        await Contributor("contacts").ExportAsync(person.Subject(inScope), Scope(inScope), writer, default);

        Assert.Empty(writer.Entries);
    }

    [Fact]
    public async Task Export_splits_large_collections_into_pages()
    {
        var tenant = TestPerson.NewTenant();
        var person = TestPerson.New();
        var documents = Enumerable.Range(0, MongoPersonalDataContributors.PageSize * 2 + 3)
            .Select(i => new BsonDocument { ["tenant_id"] = tenant, ["participant_id"] = person.Email, ["n"] = i });
        await _database.GetCollection<BsonDocument>("documents").InsertManyAsync(documents);

        var writer = new RecordingWriter();
        await Contributor("documents").ExportAsync(person.Subject(tenant), Scope(tenant), writer, default);

        Assert.Equal(new[] { "documents/0001.json", "documents/0002.json", "documents/0003.json" }, writer.Entries.Keys);
        Assert.Equal(MongoPersonalDataContributors.PageSize * 2 + 3, writer.Entries.Values.Sum(page => page.Count));
    }

    [Fact]
    public async Task Export_decrypts_message_text()
    {
        var tenant = TestPerson.NewTenant();
        var person = TestPerson.New();
        await MongoPersonalDataSourcesTests.Seeds["conversations"](_database, person, tenant);

        var writer = new RecordingWriter();
        await Contributor("conversations").ExportAsync(person.Subject(tenant), Scope(tenant), writer, default);

        Assert.Equal("plain:hello", writer.Entries["conversation_message/0001.json"][0]["text"].AsString);
    }

    [Fact]
    public async Task Export_decrypts_webhook_headers_and_masks_credentials()
    {
        var tenant = TestPerson.NewTenant();
        var person = TestPerson.New();
        await Insert("webhook_incomings", new()
        {
            ["tenant_id"] = tenant, ["workflow_id"] = person.WorkflowId(tenant), ["headers_encrypted"] = "cipher"
        });
        _decryptor.Setup(x => x.DecryptWebhookHeaders("cipher")).Returns(
            """[{"name":"Authorization","value":"Bearer secret"},{"name":"X-Trace","value":"abc"}]""");

        var writer = new RecordingWriter();
        await Contributor("webhooks").ExportAsync(person.Subject(tenant), Scope(tenant), writer, default);

        var exported = writer.Entries["webhook_incomings/0001.json"][0];
        Assert.False(exported.Contains("headers_encrypted"));
        var headers = exported["headers"].AsBsonArray.Select(header => header.AsBsonDocument).ToList();
        Assert.Equal("***", headers.Single(header => header["name"] == "Authorization")["value"].AsString);
        Assert.Equal("abc", headers.Single(header => header["name"] == "X-Trace")["value"].AsString);
    }

    [Fact]
    public async Task Export_leaves_out_key_hashes_and_secret_values()
    {
        var tenant = TestPerson.NewTenant();
        var person = TestPerson.New();
        await Insert("api_keys", new() { ["tenant_id"] = tenant, ["participant_id"] = person.Email, ["hashed_key"] = "hash", ["name"] = "k" });
        await Insert("secret_vault", new() { ["tenant_id"] = tenant, ["user_id"] = person.UserId, ["encrypted_value"] = "enc", ["key"] = "s" });

        var writer = new RecordingWriter();
        await Contributor("credentials").ExportAsync(person.Subject(tenant), Scope(tenant), writer, default);

        var apiKey = writer.Entries["api_keys/0001.json"][0];
        var secret = writer.Entries["secret_vault/0001.json"][0];
        Assert.False(apiKey.Contains("hashed_key"));
        Assert.Equal("k", apiKey["name"].AsString);
        Assert.False(secret.Contains("encrypted_value"));
        Assert.Equal("s", secret["key"].AsString);
    }

    [Fact]
    public async Task Ownership_export_keeps_only_the_record_identity_and_the_persons_own_ids()
    {
        var tenant = TestPerson.NewTenant();
        var person = TestPerson.New();
        await Insert("agents", new()
        {
            ["tenant"] = tenant,
            ["name"] = "agent-a",
            ["created_by"] = person.UserId,
            ["updated_by"] = "someone-else",
            ["read_access"] = new BsonArray { person.UserId, "someone-else" },
            ["configuration"] = "secret settings"
        });

        var writer = new RecordingWriter();
        await Contributor("ownership").ExportAsync(person.Subject(tenant), Scope(tenant), writer, default);

        var agent = writer.Entries["agents/0001.json"][0];
        Assert.Equal("agent-a", agent["name"].AsString);
        Assert.Equal(person.UserId, agent["created_by"].AsString);
        Assert.False(agent.Contains("updated_by"));
        Assert.Equal(new BsonArray { person.UserId }, agent["read_access"].AsBsonArray);
        Assert.False(agent.Contains("configuration"));
    }

    [Theory]
    [MemberData(nameof(DeleteAreaNames))]
    public async Task Erase_deletes_the_persons_records_and_keeps_others(string area)
    {
        var tenant = TestPerson.NewTenant();
        var person = TestPerson.New();
        var other = TestPerson.New();
        await MongoPersonalDataSourcesTests.Seeds[area](_database, person, tenant);
        await MongoPersonalDataSourcesTests.Seeds[area](_database, other, tenant);

        var result = await Contributor(area).EraseAsync(person.Subject(tenant), Scope(tenant), default);

        Assert.Equal(Area(area).Collections.Count, result.ItemsAffected);
        Assert.All(await CountAsync(area, person, tenant), count => Assert.Equal(0, count.Records));
        Assert.All(await CountAsync(area, other, tenant), count => Assert.Equal(1, count.Records));
    }

    [Theory]
    [MemberData(nameof(DeleteAreaNames))]
    public async Task Erase_can_be_repeated(string area)
    {
        var tenant = TestPerson.NewTenant();
        var person = TestPerson.New();
        await MongoPersonalDataSourcesTests.Seeds[area](_database, person, tenant);
        var contributor = Contributor(area);

        await contributor.EraseAsync(person.Subject(tenant), Scope(tenant), default);
        var again = await contributor.EraseAsync(person.Subject(tenant), Scope(tenant), default);

        Assert.Equal(0, again.ItemsAffected);
    }

    [Fact]
    public async Task Erase_leaves_other_tenants_alone()
    {
        var inScope = TestPerson.NewTenant();
        var outOfScope = TestPerson.NewTenant();
        var person = TestPerson.New();
        await MongoPersonalDataSourcesTests.Seeds["contacts"](_database, person, outOfScope);

        await Contributor("contacts").EraseAsync(person.Subject(inScope), Scope(inScope), default);

        Assert.All(await CountAsync("contacts", person, outOfScope), count => Assert.Equal(1, count.Records));
    }

    [Fact]
    public async Task Erase_removes_every_message_in_the_persons_threads()
    {
        var tenant = TestPerson.NewTenant();
        var person = TestPerson.New();
        var threadId = await MongoPersonalDataSourcesTests.SeedThreadAsync(_database, person, tenant, person.Email);
        await Insert("conversation_message", new() { ["thread_id"] = threadId, ["tenant_id"] = tenant, ["participant_id"] = "agent" });

        await Contributor("conversations").EraseAsync(person.Subject(tenant), Scope(tenant), default);

        var left = await _database.GetCollection<BsonDocument>("conversation_message")
            .CountDocumentsAsync(Builders<BsonDocument>.Filter.Eq("thread_id", threadId));
        Assert.Equal(0, left);
    }

    [Fact]
    public async Task Erase_deletes_secret_values_from_the_secret_store()
    {
        var tenant = TestPerson.NewTenant();
        var person = TestPerson.New();
        var secretId = ObjectId.GenerateNewId();
        await Insert("secret_vault", new() { ["_id"] = secretId, ["tenant_id"] = tenant, ["user_id"] = person.UserId });

        await Contributor("credentials").EraseAsync(person.Subject(tenant), Scope(tenant), default);

        _secretStore.Verify(x => x.DeleteAsync(secretId.ToString(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData("usage")]
    [InlineData("audit")]
    [InlineData("ownership")]
    [InlineData("account")]
    public async Task Areas_needing_anonymisation_report_an_error_and_change_nothing(string area)
    {
        var tenant = TestPerson.NewTenant();
        var person = TestPerson.New();
        await MongoPersonalDataSourcesTests.Seeds[area](_database, person, tenant);
        var before = await CountAsync(area, person, tenant);

        var error = await Assert.ThrowsAsync<PrivacyRequestException>(
            () => Contributor(area).EraseAsync(person.Subject(tenant), Scope(tenant), default));

        Assert.Contains("not implemented yet", error.Message);
        Assert.Equal(before, await CountAsync(area, person, tenant));
    }

    [Fact]
    public async Task Webhooks_erase_deletes_incoming_calls_then_reports_deliveries_as_not_implemented()
    {
        var tenant = TestPerson.NewTenant();
        var person = TestPerson.New();
        await MongoPersonalDataSourcesTests.Seeds["webhooks"](_database, person, tenant);

        var error = await Assert.ThrowsAsync<PrivacyRequestException>(
            () => Contributor("webhooks").EraseAsync(person.Subject(tenant), Scope(tenant), default));

        Assert.Contains("webhook_deliveries", error.Message);
        var counts = (await CountAsync("webhooks", person, tenant)).ToDictionary(count => count.Collection, count => count.Records);
        Assert.Equal(0, counts["webhook_incomings"]);
        Assert.Equal(1, counts["webhook_deliveries"]);
    }

    private static PersonalDataArea Area(string name) => MongoPersonalDataSources.Areas.Single(area => area.Name == name);

    private static PrivacyScope Scope(string tenant) => new() { TenantIds = [tenant] };

    private Task Insert(string collection, BsonDocument document) =>
        MongoPersonalDataSourcesTests.Insert(_database, collection, document);

    private IDatabaseService DatabaseService()
    {
        var databaseService = new Mock<IDatabaseService>();
        databaseService.Setup(x => x.GetDatabaseAsync()).ReturnsAsync(_database);
        return databaseService.Object;
    }

    private MongoPersonalDataContributor Contributor(string area) => new(
        Area(area),
        MongoPersonalDataContributors.OrderOf(Area(area)),
        MongoPersonalDataContributors.Rules[area],
        DatabaseService(),
        _decryptor.Object,
        _secretStore.Object);

    private async Task<IReadOnlyList<PersonalDataCount>> CountAsync(string area, TestPerson person, string tenant) =>
        await new MongoPersonalDataSource(Area(area), DatabaseService())
            .CountAsync(person.Subject(tenant), Scope(tenant), default);

    /// <summary>Keeps every entry written, in order.</summary>
    private sealed class RecordingWriter : IExportWriter
    {
        public Dictionary<string, List<BsonDocument>> Entries { get; } = new();

        public Task WriteJsonAsync(string path, object data, CancellationToken cancellationToken)
        {
            Entries.Add(path, ((IEnumerable<BsonDocument>)data).ToList());
            return Task.CompletedTask;
        }

        public Task WriteFileAsync(string path, Stream content, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }
}
