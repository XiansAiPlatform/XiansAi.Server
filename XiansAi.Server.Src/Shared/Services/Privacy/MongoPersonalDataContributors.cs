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

    /// <summary>Only the record's identity and the person's own IDs.</summary>
    Reference,

    /// <summary>The whole account, with memberships limited to the scope's tenants.</summary>
    Account
}

/// <summary>How a collection's documents are erased.</summary>
internal enum ErasureAction
{
    Delete,

    /// <summary>Delete the documents and their secret values.</summary>
    DeleteWithSecretValues,

    /// <summary>Remove the contacts from health checks, then delete them.</summary>
    DeleteAndUnlinkHealthChecks,

    /// <summary>Keep the documents but replace the person's IDs with <c>erased-user</c>.</summary>
    Anonymise,

    /// <summary>Delete only when the request includes the account.</summary>
    DeleteWithAccount
}

/// <param name="Export">How the collection's documents appear in an export.</param>
/// <param name="Erasure">How the collection's documents are erased.</param>
/// <param name="SecretFields">Fields left out of the export.</param>
/// <param name="PersonFields">Fields holding one person ID, anonymised on erasure.</param>
/// <param name="PersonArrayFields">Fields holding a list of person IDs; the person is removed on erasure.</param>
/// <param name="OwnOrUnattributedFields">
/// Export only documents where one of these fields is the person, or the first is empty. Leaves out other
/// participants' messages.
/// </param>
internal sealed record CollectionRules(
    ExportShape Export,
    ErasureAction Erasure,
    IReadOnlyList<string>? SecretFields = null,
    IReadOnlyList<string>? PersonFields = null,
    IReadOnlyList<string>? PersonArrayFields = null,
    IReadOnlyList<string>? OwnOrUnattributedFields = null);

/// <summary>Export and erasure rules for every collection in <see cref="MongoPersonalDataSources.Areas"/>.</summary>
internal static class MongoPersonalDataContributors
{
    /// <summary>Documents per export file.</summary>
    public const int PageSize = 500;

    /// <summary>Replaces the person's IDs in records that are kept.</summary>
    public const string ErasedUser = "erased-user";

    /// <summary>Tenant record fields that hold one person ID.</summary>
    public static readonly string[] OwnershipFields = ["created_by", "updated_by", "reverted_by", "participant_id"];

    /// <summary>Tenant record fields that hold a list of person IDs.</summary>
    public static readonly string[] OwnershipArrayFields = ["owner_access", "read_access", "write_access"];

    private static readonly CollectionRules FullDelete = new(ExportShape.Full, ErasureAction.Delete);

    private static readonly CollectionRules ReferenceAnonymise = new(
        ExportShape.Reference, ErasureAction.Anonymise, PersonFields: OwnershipFields, PersonArrayFields: OwnershipArrayFields);

    /// <summary>Rules by area, then collection. Every area and collection must be listed.</summary>
    public static readonly IReadOnlyDictionary<string, IReadOnlyDictionary<string, CollectionRules>> Rules =
        new Dictionary<string, IReadOnlyDictionary<string, CollectionRules>>
        {
            ["conversations"] = new Dictionary<string, CollectionRules>
            {
                ["conversation_thread"] = FullDelete,
                ["conversation_message"] = new(ExportShape.MessageText, ErasureAction.Delete,
                    OwnOrUnattributedFields: ["participant_id"]),
                ["message_feedback"] = new(ExportShape.Full, ErasureAction.Delete,
                    OwnOrUnattributedFields: ["participant_id", "submitted_by"])
            },
            ["contacts"] = new Dictionary<string, CollectionRules>
            {
                ["contacts"] = new(ExportShape.Full, ErasureAction.DeleteAndUnlinkHealthChecks)
            },
            ["invitations"] = new Dictionary<string, CollectionRules>
            {
                ["user_invitations"] = new(ExportShape.WithoutSecrets, ErasureAction.Delete, ["token"])
            },
            ["documents"] = new Dictionary<string, CollectionRules> { ["documents"] = FullDelete },
            ["activity-and-logs"] = new Dictionary<string, CollectionRules>
            {
                ["logs"] = FullDelete,
                ["activity_history"] = FullDelete
            },
            // Kept for totals and the audit trail, without the person's IDs.
            ["usage"] = new Dictionary<string, CollectionRules>
            {
                ["usage_metrics"] = new(ExportShape.Full, ErasureAction.Anonymise, PersonFields: ["participant_id"])
            },
            ["audit"] = new Dictionary<string, CollectionRules>
            {
                ["audit_logs"] = new(ExportShape.Full, ErasureAction.Anonymise, PersonFields: ["participant_id", "logged_in_user"])
            },
            ["webhooks"] = new Dictionary<string, CollectionRules>
            {
                ["webhook_incomings"] = new(ExportShape.WebhookIncoming, ErasureAction.Delete),
                // The payload is about the person, so deliveries are deleted, pending ones too.
                ["webhook_deliveries"] = FullDelete
            },
            ["credentials"] = new Dictionary<string, CollectionRules>
            {
                ["api_keys"] = new(ExportShape.WithoutSecrets, ErasureAction.Delete, ["hashed_key"]),
                ["certificates"] = FullDelete,
                ["secret_vault"] = new(ExportShape.WithoutSecrets, ErasureAction.DeleteWithSecretValues, ["encrypted_value"])
            },
            // Tenant records are never deleted, only anonymised.
            ["ownership"] = MongoPersonalDataSources.Areas.Single(area => area.Name == "ownership").Collections
                .ToDictionary(collection => collection.Name, _ => ReferenceAnonymise),
            ["account"] = new Dictionary<string, CollectionRules>
            {
                ["users"] = new(ExportShape.Account, ErasureAction.DeleteWithAccount)
            }
        };

    /// <summary>Run order follows the list of areas, so the account runs last.</summary>
    public static int OrderOf(PersonalDataArea area) =>
        (MongoPersonalDataSources.Areas.ToList().IndexOf(area) + 1) * 10;
}

/// <summary>Exports and erases one MongoDB data area, using the same filters as discovery.</summary>
internal sealed class MongoPersonalDataContributor : IPersonalDataContributor
{
    private const string Masked = "***";

    // Secret values deleted at the same time.
    private const int SecretDeleteConcurrency = 8;

    // Fields kept in a Reference export, besides the person's own IDs.
    private static readonly string[] ReferenceFields = ["_id", "name", "tenant", "tenant_id", "created_at", "updated_at"];

    // Fields that can hold the person's ID.
    private static readonly string[] PersonFields =
        [.. MongoPersonalDataContributors.OwnershipFields, .. MongoPersonalDataContributors.OwnershipArrayFields];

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
            var rules = _rules[collection.Name];
            var filter = ExportFilter(await collection.Filter(database, subject, scope, cancellationToken), rules, subject);
            if (filter == null)
            {
                continue;
            }

            using var cursor = await database.GetCollection<BsonDocument>(collection.Name)
                .Find(filter, new FindOptions { BatchSize = MongoPersonalDataContributors.PageSize })
                .Sort(Builders<BsonDocument>.Sort.Ascending("_id"))
                .ToCursorAsync(cancellationToken);

            var page = 0;
            while (await cursor.MoveNextAsync(cancellationToken))
            {
                var documents = cursor.Current.Select(document => Shape(document, rules, personIds, subject, scope)).ToList();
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
    /// Deletes or anonymises the person's documents, dependents first (messages before threads). Safe to repeat:
    /// erased documents no longer match the filter.
    /// </summary>
    public async Task<ContributorErasureResult> EraseAsync(
        PrivacySubject subject, PrivacyScope scope, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(subject);
        ArgumentNullException.ThrowIfNull(scope);

        var database = await _databaseService.GetDatabaseAsync();
        var personIds = PrivacyFilters.PersonIds(subject);
        var affected = 0L;
        var notes = new List<string>();

        foreach (var collection in _area.Collections.Reverse())
        {
            // Built here so it sees what earlier steps left.
            var filter = await collection.Filter(database, subject, scope, cancellationToken);
            if (filter == null)
            {
                continue;
            }

            var rules = _rules[collection.Name];
            var documents = database.GetCollection<BsonDocument>(collection.Name);
            switch (rules.Erasure)
            {
                case ErasureAction.Delete:
                    affected += (await documents.DeleteManyAsync(filter, cancellationToken)).DeletedCount;
                    break;

                case ErasureAction.DeleteWithSecretValues:
                    await DeleteSecretValuesAsync(documents, filter, cancellationToken);
                    affected += (await documents.DeleteManyAsync(filter, cancellationToken)).DeletedCount;
                    break;

                case ErasureAction.DeleteAndUnlinkHealthChecks:
                    await UnlinkHealthChecksAsync(database, documents, filter, subject, scope, cancellationToken);
                    affected += (await documents.DeleteManyAsync(filter, cancellationToken)).DeletedCount;
                    break;

                case ErasureAction.Anonymise:
                    affected += await AnonymiseAsync(documents, filter, rules, personIds, cancellationToken);
                    break;

                case ErasureAction.DeleteWithAccount when scope.IncludeAccount:
                    affected += (await documents.DeleteManyAsync(filter, cancellationToken)).DeletedCount;
                    break;

                case ErasureAction.DeleteWithAccount:
                    notes.Add("The account was kept because the request does not include it.");
                    break;

                default:
                    throw new InvalidOperationException($"Unknown erasure action {rules.Erasure}.");
            }
        }

        return new ContributorErasureResult(affected, notes);
    }

    // Exports only the person's own and agent messages. Erasure still deletes the whole thread.
    private static FilterDefinition<BsonDocument>? ExportFilter(
        FilterDefinition<BsonDocument>? filter, CollectionRules rules, PrivacySubject subject)
    {
        if (filter == null || rules.OwnOrUnattributedFields is not { Count: > 0 } fields)
        {
            return filter;
        }

        var personIds = PrivacyFilters.PersonIds(subject);
        var own = fields.Select(field => PrivacyFilters.AnyOf(field, personIds))
            .Append(Builders<BsonDocument>.Filter.Eq(fields[0], BsonNull.Value))
            .ToArray();
        return PrivacyFilters.All(filter, PrivacyFilters.Either(own));
    }

    // Changes a field only where it holds the person's ID; other people's IDs stay.
    private static async Task<long> AnonymiseAsync(
        IMongoCollection<BsonDocument> documents,
        FilterDefinition<BsonDocument> filter,
        CollectionRules rules,
        IReadOnlyList<string> personIds,
        CancellationToken cancellationToken)
    {
        var matched = await documents.CountDocumentsAsync(filter, cancellationToken: cancellationToken);
        if (matched == 0)
        {
            return 0;
        }

        var naming = Builders<BsonDocument>.Filter;
        foreach (var field in rules.PersonFields ?? [])
        {
            await documents.UpdateManyAsync(
                filter & naming.In(field, personIds),
                Builders<BsonDocument>.Update.Set(field, MongoPersonalDataContributors.ErasedUser),
                cancellationToken: cancellationToken);
        }

        foreach (var field in rules.PersonArrayFields ?? [])
        {
            await documents.UpdateManyAsync(
                filter & naming.In(field, personIds),
                Builders<BsonDocument>.Update.PullAll(field, personIds),
                cancellationToken: cancellationToken);
        }

        return matched;
    }

    // Removes the contacts' IDs from health checks. Runs before the delete, so a retry still finds them.
    private static async Task UnlinkHealthChecksAsync(
        IMongoDatabase database,
        IMongoCollection<BsonDocument> contacts,
        FilterDefinition<BsonDocument> filter,
        PrivacySubject subject,
        PrivacyScope scope,
        CancellationToken cancellationToken)
    {
        var ids = await contacts.Find(filter)
            .Project(Builders<BsonDocument>.Projection.Include("_id"))
            .ToListAsync(cancellationToken);
        var contactIds = ids.Select(id => id["_id"].ToString()!).ToList();
        var checks = PrivacyFilters.All(
            PrivacyFilters.InScope("tenant_id", subject, scope),
            PrivacyFilters.AnyOf("notify_contact_ids", contactIds));
        if (checks == null)
        {
            return;
        }

        await database.GetCollection<BsonDocument>("agent_health_checks").UpdateManyAsync(
            checks,
            Builders<BsonDocument>.Update.PullAll("notify_contact_ids", contactIds),
            cancellationToken: cancellationToken);
    }

    private async Task DeleteSecretValuesAsync(
        IMongoCollection<BsonDocument> documents, FilterDefinition<BsonDocument> filter, CancellationToken cancellationToken)
    {
        var ids = await documents.Find(filter)
            .Project(Builders<BsonDocument>.Projection.Include("_id"))
            .ToListAsync(cancellationToken);

        // The store is safe to call concurrently; the limit avoids throttling on remote stores such as Key Vault.
        await Parallel.ForEachAsync(
            ids.Select(id => id["_id"].ToString()!),
            new ParallelOptions { MaxDegreeOfParallelism = SecretDeleteConcurrency, CancellationToken = cancellationToken },
            async (secretId, token) => await _secretStore.DeleteAsync(secretId, token));
    }

    private BsonDocument Shape(
        BsonDocument document, CollectionRules rules, IReadOnlySet<string> personIds, PrivacySubject subject, PrivacyScope scope)
    {
        switch (rules.Export)
        {
            case ExportShape.Account:
                return scope.AllTenants ? document : WithScopedMemberships(document, subject);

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
        var headers = json == null ? null : TryReadHeaders(json);
        if (headers == null)
        {
            document["headers_unavailable"] = true;
            return document;
        }

        // Names are trimmed before the check, as WebhookIncoming.MaskCredentialHeaders does.
        document["headers"] = new BsonArray(headers.Where(header => header != null).Select(header => new BsonDocument
        {
            ["name"] = Text(header.Name),
            ["value"] = WebhookIncoming.CredentialHeaders.Contains(header.Name?.Trim() ?? string.Empty)
                ? Masked
                : Text(header.Value)
        }));
        return document;
    }

    // JSON can hold null where the model expects a string.
    private static BsonValue Text(string? value) => value == null ? BsonNull.Value : new BsonString(value);

    // Headers that decrypt to unexpected JSON are reported as unavailable instead of failing the export.
    private static List<WebhookIncomingHeader>? TryReadHeaders(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<List<WebhookIncomingHeader>>(json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // Hides the person's roles in tenants outside the scope.
    private static BsonDocument WithScopedMemberships(BsonDocument document, PrivacySubject subject)
    {
        if (document.TryGetValue("tenant_roles", out var roles) && roles.IsBsonArray)
        {
            var tenants = subject.TenantIds.ToHashSet(StringComparer.Ordinal);
            document["tenant_roles"] = new BsonArray(roles.AsBsonArray.Where(role =>
                role.IsBsonDocument
                && role.AsBsonDocument.TryGetValue("tenant", out var tenant)
                && tenant.IsString
                && tenants.Contains(tenant.AsString)));
        }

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
