using Microsoft.AspNetCore.SignalR;
using MongoDB.Bson;
using MongoDB.Driver;
using Shared.Data;
using Shared.Repositories;
using Features.UserApi.Websocket;
using Features.UserApi.Utils;
using System.Text.Json;
using MongoDB.Driver.Linq;
using Shared.Services;
using Shared.Utils;


namespace Features.UserApi.Services
{
    public class MongoChangeStreamService : BackgroundService
    {
        // Skip the ListCollectionNames + CreateCollection roundtrip on reconnects after the
        // first successful WatchAsync. Instance (not static) so each test host with its own
        // Mongo2Go replica set still creates conversation_message and checks topology.
        private bool _collectionEnsured = false;

        // Skip the replica-set support check after it has passed once for this host.
        private bool _changeStreamSupportEnsured = false;

        private readonly IServiceScopeFactory _scopeFactory;
        private readonly ILogger<MongoChangeStreamService> _logger;
        private readonly IMessageEventPublisher _messageEventPublisher;
        private readonly ISecureEncryptionService _encryptionService;
        private readonly IMongoDBConfig _mongoConfig;
        private readonly string _uniqueSecret;

        public MongoChangeStreamService(
            IServiceScopeFactory scopeFactory,
            ILogger<MongoChangeStreamService> logger,
            IMessageEventPublisher messageEventPublisher,
            ISecureEncryptionService encryptionService,
            IMongoDBConfig mongoConfig,
            IConfiguration configuration
            )
        {
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
            _scopeFactory = scopeFactory ?? throw new ArgumentNullException(nameof(scopeFactory));
            _messageEventPublisher = messageEventPublisher ?? throw new ArgumentNullException(nameof(messageEventPublisher));
            _encryptionService = encryptionService ?? throw new ArgumentNullException(nameof(encryptionService));
            _mongoConfig = mongoConfig ?? throw new ArgumentNullException(nameof(mongoConfig));
        
            // Get the unique secret for conversation messages
            _uniqueSecret = configuration["EncryptionKeys:UniqueSecrets:ConversationMessageKey"] ?? string.Empty;
            if (string.IsNullOrWhiteSpace(_uniqueSecret))
            {
                _logger.LogWarning("EncryptionKeys:UniqueSecrets:ConversationMessageKey is not configured. Using the base secret value.");
                var baseSecret = configuration["EncryptionKeys:BaseSecret"];
                if (string.IsNullOrWhiteSpace(baseSecret))
                {
                    throw new InvalidOperationException("EncryptionKeys:BaseSecret is not configured");
                }
                _uniqueSecret = baseSecret;
            }
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            // GetDatabaseAsync completes synchronously (Task.FromResult), so without an
            // initial yield this method can block IHostedService startup on WatchAsync /
            // Mongo retries before Kestrel binds.
            await Task.Yield();

            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    using var scope = _scopeFactory.CreateScope();
                    var databaseService = scope.ServiceProvider.GetRequiredService<IDatabaseService>();
                    var pendingRequestService = scope.ServiceProvider.GetRequiredService<IPendingRequestService>();
                    var hubContext = scope.ServiceProvider.GetRequiredService<IHubContext<ChatHub>>();
                    var tenantHubContext = scope.ServiceProvider.GetRequiredService<IHubContext<TenantChatHub>>();
                    var database = await databaseService.GetDatabaseAsync();

                    // The support check runs inside the retry loop: an unhandled exception in
                    // ExecuteAsync stops the whole host (BackgroundServiceExceptionBehavior.StopHost),
                    // so a transient Mongo outage at startup must hit the catch blocks below and
                    // retry instead of escaping.
                    if (!_changeStreamSupportEnsured)
                    {
                        var changeStreamsAvailable = await MongoDeployment.SupportsChangeStreamsAsync(
                            database, _mongoConfig.Provider, _logger, stoppingToken);

                        if (!changeStreamsAvailable)
                        {
                            _logger.LogWarning(
                                "MongoDB deployment does not support change streams (standalone instance detected). " +
                                "Live SignalR/SSE message push is disabled until MongoDB runs as a replica set.");
                            // Sleeps until shutdown; the cancellation lands in the
                            // OperationCanceledException handler below, which stops the loop.
                            await Task.Delay(Timeout.Infinite, stoppingToken);
                            return;
                        }

                        _changeStreamSupportEnsured = true;
                    }
                    var collectionName = "conversation_message";
                    var collection = database.GetCollection<ConversationMessage>(collectionName);

                    // Ensure collection exists — only on first iteration; subsequent reconnects skip this
                    // to avoid a ListCollectionNames round-trip on every transient-error recovery.
                    if (!_collectionEnsured)
                    {
                        var exists = await MongoRetryHelper.ExecuteWithRetryAsync(async () =>
                        {
                            var collections = await database.ListCollectionNamesAsync(cancellationToken: stoppingToken);
                            return await collections.ToListAsync(stoppingToken);
                        }, _logger, maxRetries: 5, baseDelayMs: 1000, operationName: "ListCollectionNames", cancellationToken: stoppingToken);

                        if (!exists.Contains(collectionName))
                        {
                            await MongoRetryHelper.ExecuteWithRetryAsync(async () =>
                            {
                                await database.CreateCollectionAsync(collectionName, cancellationToken: stoppingToken);
                            }, _logger, maxRetries: 5, baseDelayMs: 1000, operationName: "CreateCollection", cancellationToken: stoppingToken);
                        }

                        _collectionEnsured = true;
                    }

                    var pipeline = new EmptyPipelineDefinition<ChangeStreamDocument<ConversationMessage>>()
                       .Match(change =>
                                    change.OperationType == ChangeStreamOperationType.Insert ||
                                    change.OperationType == ChangeStreamOperationType.Update ||
                                    change.OperationType == ChangeStreamOperationType.Replace
                        )
                        .Project(change => new
                        {
                            Id = change.ResumeToken, // this is the resume token (_id)
                            FullDocument = change.FullDocument,
                            OperationType = change.OperationType
                        });
                    var options = new ChangeStreamOptions
                    {
                        FullDocument = ChangeStreamFullDocumentOption.UpdateLookup
                    };

                    // Wrap WatchAsync with retry logic to handle initial connection failures
                    using var cursor = await MongoRetryHelper.ExecuteWithRetryAsync(
                        async () => await collection.WatchAsync(pipeline, options, cancellationToken: stoppingToken),
                        _logger,
                        maxRetries: 5,
                        baseDelayMs: 2000,
                        operationName: "WatchChangeStream",
                        cancellationToken: stoppingToken);

                    // WaitAsync so host shutdown does not sit out the driver's server-selection
                    // timeout when MoveNextAsync ignores the stopping token.
                    while (await cursor.MoveNextAsync(stoppingToken).WaitAsync(stoppingToken))
                    {
                        if (stoppingToken.IsCancellationRequested) break;

                        var changeBatch = cursor.Current;
                        if (changeBatch == null) continue;

                        foreach(var changeDoc in changeBatch)
                        {
                            if (stoppingToken.IsCancellationRequested) break;

                            var message = changeDoc.FullDocument;
                            if (message == null) continue;

                            // Tool-call records are for the agent only: never pushed to users,
                            // never answer a pending request, and their payload is not logged.
                            if (message.MessageType == MessageType.ToolCall) continue;

                            if (message.Origin != null && message.Origin.StartsWith("app:"))
                            {
                                var processedEventRepository = scope.ServiceProvider.GetRequiredService<IProcessedEventRepository>();
                                if(await processedEventRepository.CreateProcessedEventAsync(message.Id))
                                {
                                    _logger.LogInformation("Processing new message with Id {MessageId} and Scope {Scope}", message.Id, message.Scope);
                                }
                                else
                                {
                                    _logger.LogInformation("Skipping already processed message with Id {MessageId} and Scope {Scope}", message.Id, message.Scope);
                                    continue; // Skip already processed message 
                                }
                            } 

                            // Convert BSON metadata to native .NET objects before sending via SignalR
                            ConvertBsonMetadataToObjectInternal(message);

                            // Decrypt the message text
                            DecryptMessageText(message);
                            ConversationMessageReadRules.ApplyReadStatusRule(message);

                            var groupId = MessageGroupKey.ForParticipant(message.WorkflowId, message.ParticipantId, message.TenantId);
                            var tenantGroupId = MessageGroupKey.ForTenant(message.WorkflowId, message.TenantId);

                            // Check if this is a response to a pending synchronous request
                            if (message.Direction == MessageDirection.Outgoing && !string.IsNullOrEmpty(message.RequestId))
                            {
                                try
                                {
                                    _logger.LogDebug("Completing pending request {RequestId} with outgoing message {MessageId}",
                                        message.RequestId, message.Id);
                                    pendingRequestService.CompleteRequest(message.RequestId, message, message.MessageType);
                                }
                                catch (Exception ex)
                                {
                                    _logger.LogWarning(ex, "Error completing pending request {RequestId}", message.RequestId);
                                }
                            }

                            // Existing SignalR broadcasting logic (updated for proper handoff routing)
                            if (message.Direction == MessageDirection.Outgoing || message.MessageType == MessageType.Handoff)
                            {
                                // perf: send all SignalR notifications for the same message concurrently
                                // instead of awaiting each one sequentially. The sends are independent
                                // (different clients/groups/methods) so no ordering constraint applies.
                                if (message.MessageType == MessageType.Handoff)
                                {
                                    // Handoff messages get their own dedicated event
                                    _logger.LogDebug("Sending handoff message to group {GroupId}: {Message}",
                                        groupId, JsonSerializer.Serialize(message));
                                    await Task.WhenAll(
                                        hubContext.Clients.Group(groupId)
                                            .SendAsync("ReceiveHandoff", message, cancellationToken: stoppingToken),
                                        tenantHubContext.Clients.Group(tenantGroupId)
                                            .SendAsync("ReceiveHandoff", message, cancellationToken: stoppingToken)
                                    );
                                }
                                else if (message.MessageType == MessageType.Data)
                                {
                                    // Data/Metadata messages (no text content)
                                    _logger.LogDebug("Sending metadata to group {GroupId}: {Message}",
                                        groupId, JsonSerializer.Serialize(message));
                                    await Task.WhenAll(
                                        // TODO: Remove the backward compatibility ReceiveMetadata later
                                        hubContext.Clients.Group(groupId)
                                            .SendAsync("ReceiveMetadata", message, cancellationToken: stoppingToken),
                                        // New method names
                                        hubContext.Clients.Group(groupId)
                                            .SendAsync("ReceiveData", message, cancellationToken: stoppingToken),
                                        tenantHubContext.Clients.Group(tenantGroupId)
                                            .SendAsync("ReceiveData", message, cancellationToken: stoppingToken)
                                    );
                                }
                                else
                                {
                                    // Chat messages (with text content)
                                    _logger.LogDebug("Sending message to group {GroupId}: {Message}",
                                        groupId, JsonSerializer.Serialize(message));
                                    await Task.WhenAll(
                                        // TODO: Remove the backward compatibility ReceiveMessage later
                                        hubContext.Clients.Group(groupId)
                                            .SendAsync("ReceiveMessage", message, cancellationToken: stoppingToken),
                                        // New method names
                                        hubContext.Clients.Group(groupId)
                                            .SendAsync("ReceiveChat", message, cancellationToken: stoppingToken),
                                        tenantHubContext.Clients.Group(tenantGroupId)
                                            .SendAsync("ReceiveChat", message, cancellationToken: stoppingToken)
                                    );
                                }

                                // Publish to SSE subscribers
                                try
                                {
                                    var messageEvent = new MessageStreamEvent
                                    {
                                        Message = message,
                                        GroupId = groupId
                                    };
                                    await _messageEventPublisher.PublishMessageAsync(messageEvent, stoppingToken);
                                }
                                catch (Exception ex)
                                {
                                    _logger.LogWarning(ex, "Error publishing message event for SSE subscribers: {MessageId}", message.Id);
                                }
                            }
                            _logger.LogDebug("Sent message to group {GroupId}: {MessageId}",
                                groupId, message.Id);
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    _logger.LogInformation("MongoChangeStreamService is stopping.");
                    break;
                }
                catch (MongoCommandException ex) when (IsChangeStreamUnsupported(ex))
                {
                    _logger.LogWarning(
                        "MongoDB change streams require a replica set ({Message}). Live SignalR/SSE push is disabled.",
                        ex.Message);
                    try
                    {
                        await Task.Delay(Timeout.Infinite, stoppingToken);
                    }
                    catch (OperationCanceledException)
                    {
                        _logger.LogInformation("MongoChangeStreamService is stopping.");
                        break;
                    }
                }
                catch (MongoException ex) when (ex.HasErrorLabel("TransientTransactionError") || ex is MongoConnectionException || ex is MongoNotPrimaryException || ex is MongoNodeIsRecoveringException)
                {
                    _logger.LogWarning(ex, "MongoChangeStreamService: Transient MongoDB error. Retrying in 5 seconds...");
                    await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
                }
                catch (TimeoutException ex)
                {
                    _logger.LogWarning(ex, "MongoChangeStreamService: Timeout error. Retrying in 10 seconds...");
                    await Task.Delay(TimeSpan.FromSeconds(10), stoppingToken);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "MongoChangeStreamService: Unhandled exception. Restarting watch in 10 seconds.");
                    await Task.Delay(TimeSpan.FromSeconds(10), stoppingToken);
                }
            }
        }

        /// <summary>
        /// Whether the server rejected the watch because it cannot serve change streams at all,
        /// rather than because of a transient fault. mongod says so plainly; API-compatible engines
        /// that do not implement change streams reject `$changeStream` as an unknown stage instead.
        /// </summary>
        private static bool IsChangeStreamUnsupported(MongoCommandException ex)
        {
            if (ex.Message.Contains("only supported on replica sets", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            return ex.Message.Contains("$changeStream", StringComparison.OrdinalIgnoreCase)
                && ex.Message.Contains("Unrecognized pipeline stage", StringComparison.OrdinalIgnoreCase);
        }

        private void ConvertBsonMetadataToObjectInternal(ConversationMessage message)
        {
            if (message.Data is BsonDocument bsonDoc)
            {
                if (bsonDoc.Contains("value") && bsonDoc.ElementCount == 1)
                {
                    var valueElement = bsonDoc["value"];
                    if (valueElement.IsString)
                    {
                        string strValue = valueElement.AsString;
                        if ((strValue.StartsWith("{") && strValue.EndsWith("}")) ||
                            (strValue.StartsWith("[") && strValue.EndsWith("]")))
                        {
                            try
                            {
                                message.Data = System.Text.Json.JsonSerializer.Deserialize<object>(strValue);
                                return;
                            }
                            catch(Exception ex)
                            {
                                _logger.LogWarning(ex, "MongoChangeStreamService: Failed to deserialize string metadata value for message {MessageId}. Using raw string.", message.Id);
                                message.Data = strValue;
                                return;
                            }
                        }
                        message.Data = strValue;
                        return;
                    }
                    message.Data = ConvertBsonToNativeObjectInternal(valueElement);
                    return;
                }
                message.Data = ConvertBsonToNativeObjectInternal(bsonDoc);
            }
        }

        private object? ConvertBsonToNativeObjectInternal(BsonValue bsonValue)
        {
            switch (bsonValue.BsonType)
            {
                case BsonType.Document:
                    var doc = bsonValue.AsBsonDocument;
                    var dict = new Dictionary<string, object?>();
                    foreach (var element in doc.Elements)
                    {
                        dict[element.Name] = ConvertBsonToNativeObjectInternal(element.Value);
                    }
                    return dict;
                case BsonType.Array:
                    return bsonValue.AsBsonArray.Select(ConvertBsonToNativeObjectInternal).ToList();
                case BsonType.String:
                    return bsonValue.AsString;
                case BsonType.Boolean:
                    return bsonValue.AsBoolean;
                case BsonType.Int32:
                    return bsonValue.AsInt32;
                case BsonType.Int64:
                    return bsonValue.AsInt64;
                case BsonType.Double:
                    return bsonValue.AsDouble;
                case BsonType.Decimal128:
                    return (decimal)bsonValue.AsDecimal128;
                case BsonType.DateTime:
                    return bsonValue.ToUniversalTime();
                case BsonType.Null:
                case BsonType.Undefined:
                    return null;
                case BsonType.ObjectId:
                    return bsonValue.AsObjectId.ToString();
                default:
                    _logger.LogWarning("MongoChangeStreamService: Unhandled BSON type {BsonType} in metadata conversion. Converting to string.", bsonValue.BsonType);
                    return bsonValue.ToString();
            }
        }

        private void DecryptMessageText(ConversationMessage message)
        {
            if (!string.IsNullOrEmpty(message.Text))
            {
                try
                {
                    // Try to decrypt
                    var messageSpecificSecret = $"{_uniqueSecret}";
                    var decryptedText = _encryptionService.Decrypt(message.Text, messageSpecificSecret);
                    message.Text = decryptedText;
                    _logger.LogTrace("Successfully decrypted message {MessageId}", message.Id);
                }
                catch (FormatException)
                {
                    // Not a valid Base64 string - this is plain text
                    _logger.LogDebug("Message {MessageId} is not encrypted (invalid Base64), treating as plain text", message.Id);
                    // Leave message.Text as-is
                }
                catch (System.Security.Cryptography.AuthenticationTagMismatchException)
                {
                    // This might be Base64 data that wasn't encrypted by our system
                    _logger.LogWarning("Message {MessageId} appears to be Base64 but decryption failed (authentication tag mismatch). This might be legacy data or corrupted encryption.", message.Id);
                    // Leave message.Text as-is
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Unexpected error decrypting message {MessageId}. Text will remain as-is.", message.Id);
                    // Leave message.Text as-is
                }
            }
        }

    }
}
