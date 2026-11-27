using System.Text.Json;
using MongoDB.Bson;
using MongoDB.Driver;
using Shared.Data;
using Shared.Data.Models;
using Shared.Providers;

namespace Shared.Services.Privacy;

/// <summary>How a collection's documents appear in an export.</summary>
internal enum ExportShape
{
    /// <summary>The whole document.</summary>
    Full,

    /// <summary>The whole document, with <c>text</c> decrypted.</summary>
    MessageText,

    /// <summary>The whole document, with headers decrypted and credential headers masked.</summary>
    WebhookIncoming,

    /// <summary>The whole document, without the listed secret fields.</summary>
    WithoutSecrets,

    /// <summary>Only the record's identity and the fields that point to the person.</summary>
    Reference
}

/// <summary>How a collection's documents are erased.</summary>
internal enum ErasureAction
{
    Delete,

    /// <summary>Delete the documents and their values in the secret store.</summary>
    DeleteWithSecretValues,

    /// <summary>Needs anonymising instead of deleting. Not built yet, so erasure reports it as an error.</summary>
    NotImplemented
}

internal sealed record CollectionRules(ExportShape Export, ErasureAction Erasure, IReadOnlyList<string>? SecretFields = null);

/// <summary>Export and erasure rules for every collection in <see cref="MongoPersonalDataSources.Areas"/>.</summary>
internal static class MongoPersonalDataContributors
{
    /// <summary>Documents per export file.</summary>
    public const int PageSize = 500;

    private static readonly CollectionRules FullDelete = new(ExportShape.Full, ErasureAction.Delete);
    private static readonly CollectionRules FullPending = new(ExportShape.Full, ErasureAction.NotImplemented);
    private static readonly CollectionRules ReferencePending = new(ExportShape.Reference, ErasureAction.NotImplemented);

    /// <summary>Rules by area, then collection. Every area and collection must be listed.</summary>
    public static readonly IReadOnlyDictionary<string, IReadOnlyDictionary<string, CollectionRules>> Rules =
        new Dictionary<string, IReadOnlyDictionary<string, CollectionRules>>
        {
            ["conversations"] = new Dictionary<string, CollectionRules>
            {
                ["conversation_thread"] = FullDelete,
                ["conversation_message"] = new(ExportShape.MessageText, ErasureAction.Delete),
                ["message_feedback"] = FullDelete
            },
            ["contacts"] = new Dictionary<string, CollectionRules> { ["contacts"] = FullDelete },
            ["invitations"] = new Dictionary<string, CollectionRules> { ["user_invitations"] = FullDelete },
            ["documents"] = new Dictionary<string, CollectionRules> { ["documents"] = FullDelete },
            ["activity-and-logs"] = new Dictionary<string, CollectionRules>
            {
                ["logs"] = FullDelete,
                ["activity_history"] = FullDelete
            },
            ["usage"] = new Dictionary<string, CollectionRules> { ["usage_metrics"] = FullPending },
            ["audit"] = new Dictionary<string, CollectionRules> { ["audit_logs"] = FullPending },
            ["webhooks"] = new Dictionary<string, CollectionRules>
            {
                ["webhook_incomings"] = new(ExportShape.WebhookIncoming, ErasureAction.Delete),
                ["webhook_deliveries"] = FullPending
            },
            ["credentials"] = new Dictionary<string, CollectionRules>
            {
                ["api_keys"] = new(ExportShape.WithoutSecrets, ErasureAction.Delete, ["hashed_key"]),
                ["certificates"] = FullDelete,
                ["secret_vault"] = new(ExportShape.WithoutSecrets, ErasureAction.DeleteWithSecretValues, ["encrypted_value"])
            },
            ["ownership"] = MongoPersonalDataSources.Areas.Single(area => area.Name == "ownership").Collections
                .ToDictionary(collection => collection.Name, _ => ReferencePending),
            ["account"] = new Dictionary<string, CollectionRules> { ["users"] = FullPending }
        };

    /// <summary>Run order of an area: its position in the list, so the account area runs last.</summary>
    public static int OrderOf(PersonalDataArea area) =>
        (MongoPersonalDataSources.Areas.ToList().IndexOf(area) + 1) * 10;
}

/// <summary>Exports and erases one MongoDB data area, using the same filters as discovery.</summary>
internal sealed class MongoPersonalDataContributor : IPersonalDataContributor
{
    private const string Masked = "***";

    // Fields kept in a Reference export besides the person fields.
    private static readonly string[] ReferenceFields = ["_id", "name", "tenant", "tenant_id", "created_at", "updated_at"];

    // Fields that can point to the person. Only the person's own values are kept.
    private static readonly string[] PersonFields =
        ["created_by", "updated_by", "reverted_by", "participant_id", "owner_access", "read_access", "write_access"];

    private readonly PersonalDataArea _area;
    private readonly IReadOnlyDictionary<string, CollectionRules> _rules;
    private readonly IDatabaseService _databaseService;
    private readonly IPrivacyFieldDecryptor _decryptor;
    private readonly ISecretStoreProvider _secretStore;

    public MongoPersonalDataContributor(
        PersonalDataArea area,
        int order,
        IReadOnlyDictionary<string, CollectionRules> rules,
        IDatabaseService databaseService,
        IPrivacyFieldDecryptor decryptor,
        ISecretStoreProvider secretStore)
    {
        _area = area ?? throw new ArgumentNullException(nameof(area));
        _rules = rules ?? throw new ArgumentNullException(nameof(rules));
        _databaseService = databaseService ?? throw new ArgumentNullException(nameof(databaseService));
        _decryptor = decryptor ?? throw new ArgumentNullException(nameof(decryptor));
        _secretStore = secretStore ?? throw new ArgumentNullException(nameof(secretStore));
        Order = order;

        var missing = area.Collections.Select(collection => collection.Name).Where(name => !rules.ContainsKey(name)).ToList();
        if (missing.Count > 0)
        {
            throw new ArgumentException($"No rules for {area.Name}: {string.Join(", ", missing)}.", nameof(rules));
        }
    }

    public string Name => _area.Name;

    public int Order { get; }

    /// <summary>Writes each collection's documents as <c>&lt;collection&gt;/0001.json</c>, <c>0002.json</c>, ...</summary>
    public async Task ExportAsync(
        PrivacySubject subject, PrivacyScope scope, IExportWriter writer, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(subject);
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(writer);

        var database = await _databaseService.GetDatabaseAsync();
        var personIds = PrivacyFilters.PersonIds(subject).ToHashSet(StringComparer.Ordinal);

        foreach (var collection in _area.Collections)
        {
            var filter = await collection.Filter(database, subject, scope, cancellationToken);
            if (filter == null)
            {
                continue;
            }

            var rules = _rules[collection.Name];
            using var cursor = await database.GetCollection<BsonDocument>(collection.Name)
                .Find(filter, new FindOptions { BatchSize = MongoPersonalDataContributors.PageSize })
                .Sort(Builders<BsonDocument>.Sort.Ascending("_id"))
                .ToCursorAsync(cancellationToken);

            var page = 0;
            while (await cursor.MoveNextAsync(cancellationToken))
            {
                var documents = cursor.Current.Select(document => Shape(document, rules, personIds)).ToList();
                if (documents.Count == 0)
                {
                    continue;
                }

                page++;
                await writer.WriteJsonAsync($"{collection.Name}/{page:D4}.json", documents, cancellationToken);
            }
        }
    }

    /// <summary>
    /// Deletes the person's documents, dependents first (for example messages before their threads). Collections
    /// that need anonymising are skipped and reported by a <see cref="PrivacyRequestException"/> at the end.
    /// </summary>
    public async Task<ContributorErasureResult> EraseAsync(
        PrivacySubject subject, PrivacyScope scope, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(subject);
        ArgumentNullException.ThrowIfNull(scope);

        var database = await _databaseService.GetDatabaseAsync();
        var deleted = 0L;
        var notImplemented = new List<string>();

        foreach (var collection in _area.Collections.Reverse())
        {
            var action = _rules[collection.Name].Erasure;
            if (action == ErasureAction.NotImplemented)
            {
                notImplemented.Add(collection.Name);
                continue;
            }

            // Built just before deleting, so it reflects what earlier deletes left.
            var filter = await collection.Filter(database, subject, scope, cancellationToken);
            if (filter == null)
            {
                continue;
            }

            var documents = database.GetCollection<BsonDocument>(collection.Name);
            if (action == ErasureAction.DeleteWithSecretValues)
            {
                await DeleteSecretValuesAsync(documents, filter, cancellationToken);
            }

            deleted += (await documents.DeleteManyAsync(filter, cancellationToken)).DeletedCount;
        }

        if (notImplemented.Count > 0)
        {
            notImplemented.Reverse();
            throw new PrivacyRequestException(
                $"Erasure of {Name} is not implemented yet for: {string.Join(", ", notImplemented)}.");
        }

        return ContributorErasureResult.Of(deleted);
    }

    private async Task DeleteSecretValuesAsync(
        IMongoCollection<BsonDocument> documents, FilterDefinition<BsonDocument> filter, CancellationToken cancellationToken)
    {
        var ids = await documents.Find(filter)
            .Project(Builders<BsonDocument>.Projection.Include("_id"))
            .ToListAsync(cancellationToken);

        foreach (var id in ids)
        {
            await _secretStore.DeleteAsync(id["_id"].ToString()!, cancellationToken);
        }
    }

    private BsonDocument Shape(BsonDocument document, CollectionRules rules, IReadOnlySet<string> personIds)
    {
        switch (rules.Export)
        {
            case ExportShape.MessageText:
                if (document.TryGetValue("text", out var text) && text.IsString)
                {
                    document["text"] = _decryptor.DecryptMessageText(text.AsString);
                }

                return document;

            case ExportShape.WebhookIncoming:
                return WithHeaders(document);

            case ExportShape.WithoutSecrets:
                foreach (var field in rules.SecretFields ?? [])
                {
                    document.Remove(field);
                }

                return document;

            case ExportShape.Reference:
                return Reference(document, personIds);

            default:
                return document;
        }
    }

    private BsonDocument WithHeaders(BsonDocument document)
    {
        if (!document.TryGetValue("headers_encrypted", out var encrypted) || !encrypted.IsString)
        {
            return document;
        }

        document.Remove("headers_encrypted");
        var json = _decryptor.DecryptWebhookHeaders(encrypted.AsString);
        var headers = json == null ? null : JsonSerializer.Deserialize<List<WebhookIncomingHeader>>(json);
        if (headers == null)
        {
            document["headers_unavailable"] = true;
            return document;
        }

        document["headers"] = new BsonArray(headers.Select(header => new BsonDocument
        {
            ["name"] = header.Name,
            ["value"] = WebhookIncoming.CredentialHeaders.Contains(header.Name) ? Masked : header.Value
        }));
        return document;
    }

    private static BsonDocument Reference(BsonDocument document, IReadOnlySet<string> personIds)
    {
        var reference = new BsonDocument();
        foreach (var field in ReferenceFields)
        {
            if (document.TryGetValue(field, out var value))
            {
                reference[field] = value;
            }
        }

        foreach (var field in PersonFields)
        {
            if (!document.TryGetValue(field, out var value))
            {
                continue;
            }

            if (value.IsString && personIds.Contains(value.AsString))
            {
                reference[field] = value;
            }
            else if (value.IsBsonArray)
            {
                var own = value.AsBsonArray.Where(item => item.IsString && personIds.Contains(item.AsString)).ToList();
                if (own.Count > 0)
                {
                    reference[field] = new BsonArray(own);
                }
            }
        }

        return reference;
    }
}
