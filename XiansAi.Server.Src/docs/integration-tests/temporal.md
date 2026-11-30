# Temporal tests

Mongo-only Admin tests mock `ITemporalGatewayService`. Paths that must talk to Temporal opt in through the `AdminApiTemporal` collection, which starts **one** local Temporal CLI/dev server for the whole collection.

xUnit does not run classes in the same collection in parallel, so workflow ids stay unique without extra locking. Mongo-only tests are **not** in this collection and do not pay the CLI startup cost.

## How to run

```bash
dotnet test --filter "FullyQualifiedName~AdminApiTemporal"
```

[`run-suite.sh`](../../../XiansAi.Server.Tests/run-suite.sh) runs this collection only after the smoke gate passes, split across `TEMPORAL_SHARDS` processes (default 2). One process is still the command above.

The Echo / Knowledge / Knowledge list / Knowledge SDK / Secret Vault / Secret Vault user scope / Secret Vault SDK / Document DB / Document DB SDK / Document metadata / Document context / Webhooks / Webhook SDK / Webhook context / Files / Workflow files / Custom workflow / Child workflows / Workflow handle / Schedules / Schedule SDK / Schedule create / HITL / HITL SDK / HITL conversation / HITL last task / Cross-agent / Activations SDK / Metrics / Logging / Messaging SDK / Tenant-scoped / Tenant Temporal Xians.Lib cycles are documented separately: [Lib agent workflows](./lib-agent-workflows.md).

### Temporal CLI

[`TemporalFixture`](../../../XiansAi.Server.Tests/TestUtils/TemporalFixture.cs) calls `WorkflowEnvironment.StartLocalAsync` (`Temporalio.Testing`) with namespace `default` and the platform search attributes (`TenantId`, `Agent`, `UserId`, `IdPostfix`).

The first run may download the Temporal CLI into the user cache. Later runs reuse it. In CI or air-gapped environments, point at an existing binary:

```bash
export XIANS_TEMPORAL_CLI_PATH=/usr/local/bin/temporal
# or
export TEMPORAL_CLI_PATH=/usr/local/bin/temporal
```

## Collection and host wiring

[`AdminApiTemporalCollection`](../../../XiansAi.Server.Tests/IntegrationTests/AdminApi/AdminApiTemporalCollection.cs) is an `ICollectionFixture<TemporalFixture>`. Test classes in the collection take `(MongoDbFixture, TemporalFixture)` and pass both to [`AdminApiTemporalIntegrationTestBase`](../../../XiansAi.Server.Tests/IntegrationTests/AdminApi/AdminApiTemporalIntegrationTestBase.cs).

When the factory receives a `TemporalFixture` it:

- Sets `Temporal:FlowServerUrl` / `Temporal:FlowServerNamespace` after environment variables
- Leaves `ITemporalGatewayService` and `IActivationCleanupService` as the real implementations
- Makes `ITenantContext.GetTemporalConfigAsync()` return the fixture host and namespace

That mock keeps certificate settings and any caller of `GetTemporalConfigAsync` on the collection server. `TemporalGatewayService` reads the tenant Temporal repository itself, so a saved override still routes that origin tenant's workflows to the configured server. The tenant Temporal cluster cycle starts a second local server for that case.

## Stub worker vs Xians.Lib

Two ways a workflow actually runs:

| Mechanism | When to use | Types |
| --- | --- | --- |
| In-process stub | Admin HTTP against a known workflow type without the SDK | [`StubAgentWorkflow`](../../../XiansAi.Server.Tests/TestUtils/StubAgentWorkflow.cs), [`StubReplyActivities`](../../../XiansAi.Server.Tests/TestUtils/StubReplyActivities.cs), [`TemporalTestWorker`](../../../XiansAi.Server.Tests/TestUtils/TemporalTestWorker.cs) |
| Xians.Lib (Echo, Knowledge, Knowledge list, Knowledge SDK, Secret Vault, Secret Vault SDK, Document DB, Document DB SDK, Document metadata, Document context, Webhooks, Webhook SDK, Webhook context, Files, Workflow files, Custom workflows, Child workflows, Workflow handle, Schedules, Schedule SDK, Schedule create, HITL, HITL SDK, HITL conversation, HITL last task, Cross-agent, Activations SDK, Metrics, Logging, Messaging SDK, Tenant-scoped, Tenant Temporal) | Full system-template (or tenant-scoped) lifecycle the way production agents are authored | [Lib agent workflows](./lib-agent-workflows.md) |

The stub worker listens on a tenant queue `{tenantId}:{workflowType}`. Start it with `StartWorkerAsync(ChatTaskQueue(tenantId, flow.WorkflowType))` from the Temporal base class.

## Test classes

### `AdminApiTemporalEndpointsTests`

No worker. Covers Temporal HTTP that is valid against an empty or started-then-cancelled cluster:

- `POST .../temporal-config/test-connection`
- List workflows / types (empty page)
- Get missing workflow (400)
- List/delete schedules when none exist
- List HITL tasks (empty)
- Stats with a date range (zero counts)
- List/describe worker deployments
- Activate → get → events → cancel without a worker

### `AdminApiTemporalLifecycleTests`

Starts workflows through Admin HTTP (and a stub worker where a query/signal must complete):

- Activate / deactivate an activation (pass a real `participantId`; an empty string is sanitized and then rejected as a Temporal user id)
- Send a message and read it back from messaging history
- Heartbeat when the stub worker replies
- Workflow types after a start

### `AdminApiTemporalScheduleAndTaskTests`

- Schedule create → list → pause → resume → delete (and delete-by-activation)
- HITL task get / draft / metadata / action / stats
- Worker deployment list / describe / promote (versioned stub worker)

### `AdminApiTemporalEchoAgentLifecycleTests`

System Echo agent authored with Xians.Lib (supervisor + `ReplyAsync($"Echo: …")`), then Admin deploy / activate / chat / teardown. Details, queues, and the workflow type Lib starts: [Lib agent workflows](./lib-agent-workflows.md).

### `AdminApiTemporalKnowledgeAgentLifecycleTests`

System Knowledge agent authored with Xians.Lib (supervisor replies with `GetAsync("playbook")`). Admin tenant override, second tenant still sees system original; activation override, second agent and second activation still see the less-specific copy. Same host as Echo: [Lib agent workflows](./lib-agent-workflows.md).

### `AdminApiTemporalKnowledgeListAgentLifecycleTests`

System Knowledge list agent authored with Xians.Lib. Admin POSTs tenant knowledge; chat `"list"` is `ListAsync`. Another agent does not see the owner's names. GetAsync fallback stays on the Knowledge cycle. Same host: [Lib agent workflows](./lib-agent-workflows.md).

### `AdminApiTemporalKnowledgeSdkAgentLifecycleTests`

System Knowledge agent authored with Xians.Lib. Chat `ExecuteAsync` a Manage workflow that calls `GetAsync("playbook")` and `ListAsync` from an activity and from workflow code (system `KnowledgeActivities` stub). Fallback isolation stays on Knowledge; List agent-scoping stays on Knowledge list. Same host: [Lib agent workflows](./lib-agent-workflows.md).

### `AdminApiTemporalSecretVaultAgentLifecycleTests`

System Secret Vault agent authored with Xians.Lib. Chat commands create / fetch / update / delete via `XiansContext.CurrentAgent.Secrets` with no-arg scopes from live context. Fetch is a **strict** match (tenant / agent / participant / activation) — unlike Knowledge, there is no fallback. Admin list/fetch return metadata only. Same host: [Lib agent workflows](./lib-agent-workflows.md).

### `AdminApiTemporalSecretVaultUserScopeAgentLifecycleTests`

System Secret Vault agent authored with Xians.Lib. Admin creates tenant-scoped and user-scoped secrets (the Agent Studio shapes), and the agent writes the same two shapes. Chat fetch proves strict tenant and participant isolation, including the same participant in another tenant. Naming another tenant or participant is refused. TenantAdmin cannot read or change another tenant's secret. Admin responses never include the value. Same host: [Lib agent workflows](./lib-agent-workflows.md).

### `AdminApiTemporalSecretVaultSdkAgentLifecycleTests`

System Secret Vault agent authored with Xians.Lib. Chat `ExecuteAsync` a Manage workflow that calls TenantScope Create/Fetch/GetById/Update/List/Delete from an activity, and List/Delete from workflow code (system `SecretVaultActivities` stub). Create/Fetch/GetById/Update are refused in a workflow so the secret value never enters Temporal history. Same host: [Lib agent workflows](./lib-agent-workflows.md). Isolation remains `AdminApiTemporalSecretVaultAgentLifecycleTests`.

### `AdminApiTemporalDocumentDbAgentLifecycleTests`

System Document DB agent authored with Xians.Lib. Chat saves Type+Key JSON (`SaveAsync` / `GetByKeyAsync`); Admin `/tenants/{tenant}/data` lists, gets, updates, and creates records the agent can then read. Queries from chat are auto-scoped to agent, activation, and participant. Same host: [Lib agent workflows](./lib-agent-workflows.md).

### `AdminApiTemporalDocumentDbSdkAgentLifecycleTests`

System Document DB agent authored with Xians.Lib. Chat `"run"` calls `QueryAsync` / `GetAsync(id)` / `ExistsAsync` / `UpdateAsync` / `DeleteAsync` / `DeleteManyAsync`. A leftover save plus another participant `"query leftover"` proves Query auto-scope. Save/GetByKey and Admin CRUD stay on the Document DB cycle. Same host: [Lib agent workflows](./lib-agent-workflows.md).

### `AdminApiTemporalDocumentDbMetadataAgentLifecycleTests`

System Document DB agent authored with Xians.Lib. Chat `"run"` saves two memories tagged `agentMemoryScope` and queries with that string metadata filter. An unfiltered query still finds both. Same host: [Lib agent workflows](./lib-agent-workflows.md).

### `AdminApiTemporalDocumentDbContextAgentLifecycleTests`

System Document DB agent authored with Xians.Lib. Chat `ExecuteAsync` a Manage workflow that calls `SaveAsync` / `GetByKeyAsync` from an activity and from workflow code (system `DocumentActivities` stub). Isolation and Query/Update/Delete stay on Document DB / Document DB SDK. Same host: [Lib agent workflows](./lib-agent-workflows.md).

### `AdminApiTemporalWebhookAgentLifecycleTests`

System webhook agent authored with Xians.Lib (`DefineIntegrator` + `OnWebhook`, supervisor `agent.Webhooks.CreateAsync`). Admin `/tenants/{tenant}/webhooks` lists, creates, and deletes. Inbound `POST /api/user/webhooks/builtin` authenticates with `apikeyId` (UserApi policy is not stubbed) and waits for `context.Respond`. Other tenants and agents do not share the owner's URL; delete revokes the key (401); deactivate returns 409. Same host: [Lib agent workflows](./lib-agent-workflows.md).

### `AdminApiTemporalWebhookSdkAgentLifecycleTests`

System webhook agent authored with Xians.Lib. Integrator `WebhookResponse.NotFound` is HTTP 404. Chat SDK `DeleteAsync` revokes the key (401). Create/list/200 respond stay on the Webhooks cycle. Same host: [Lib agent workflows](./lib-agent-workflows.md).

### `AdminApiTemporalWebhookContextAgentLifecycleTests`

System webhook agent authored with Xians.Lib. Chat `ExecuteAsync` a Manage workflow that calls `CreateAsync` / `ListAsync` / `DeleteAsync` from an activity and from workflow code (system `WebhookActivities` stub). Inbound POST stays on Webhooks; non-200 respond stays on Webhook SDK. Same host: [Lib agent workflows](./lib-agent-workflows.md).

### `AdminApiTemporalFileMessagingAgentLifecycleTests`

System file-messaging agent authored with Xians.Lib (`OnFileUpload` / `ReplyWithFileAsync` / `SendFileAsync`). Admin `POST .../messaging/send/file` stores bytes in GridFS and signals `fileId` references; the handler hydrates bytes and sends a file back. Chat `SendFileAsync` is the agent-originated direction. History has refs only; Admin download is tenant-scoped. Same host: [Lib agent workflows](./lib-agent-workflows.md).

### `AdminApiTemporalCustomWorkflowAgentLifecycleTests`

System custom-workflow agent authored with Xians.Lib (`DefineCustom` + `XiansContext.Workflows`). Admin activate starts the `Activable` Onboarding workflow. Chat `ExecuteAsync` / `StartAsync` / `SignalAsync` start Inventory Check, Payment, and Approval (Temporal **client** path). Admin list/get/types/cancel those runs; a second tenant cannot GET the owner's workflow id. Parent `[WorkflowRun]` child start is the Child workflows cycle. Same host: [Lib agent workflows](./lib-agent-workflows.md).

### `AdminApiTemporalChildWorkflowAgentLifecycleTests`

System child-workflow agent authored with Xians.Lib. Chat starts a Parent `[WorkflowRun]` that `ExecuteAsync` / `StartAsync` / `SignalAsync` sibling custom types as Temporal **children**. Hold has no uniqueKey so `SignalAsync` can target `{tenant}:{agent}:Hold:{activation}`. Client-path Start/Execute/Signal stay on Custom workflows. Same host: [Lib agent workflows](./lib-agent-workflows.md).

### `AdminApiTemporalWorkflowHandleAgentLifecycleTests`

System workflow-handle agent authored with Xians.Lib. Chat (activity) `SignalWithStartAsync` Ping starts Hold, typed `GetWorkflowHandleAsync` / `QueryAsync` reads status, a second SignalWithStart hits the running execution, then `CompleteAsync`. Start/Execute/Signal stay on the Custom workflows cycle. Same host: [Lib agent workflows](./lib-agent-workflows.md).

### `AdminApiTemporalScheduleAgentLifecycleTests`

System scheduling agent authored with Xians.Lib. Activable Setup creates an interval schedule that starts Tick. Admin list/get/history/pause/resume/delete that schedule; another tenant's list does not include it. Deactivating one activation deletes its schedule and leaves a second activation's schedule. Same host: [Lib agent workflows](./lib-agent-workflows.md). Stub schedule HTTP without Lib is still `AdminApiTemporalScheduleAndTaskTests`.

### `AdminApiTemporalScheduleSdkAgentLifecycleTests`

System scheduling agent authored with Xians.Lib. Chat `ExecuteAsync` a Manage workflow that calls `ScheduleCollection` CreateIfNotExists/Exists/List/Get/Pause/Unpause/Trigger/Delete from an activity and from workflow code (system `ScheduleActivities` stub). Admin history confirms Trigger; GET by-id is 404 after Delete. Same host: [Lib agent workflows](./lib-agent-workflows.md).

### `AdminApiTemporalScheduleCreateAgentLifecycleTests`

System scheduling agent authored with Xians.Lib. Chat (activity) strict `CreateAsync` throws on a second create; `DescribeAsync` confirms the paused schedule. CreateIfNotExists / GetSnapshot stay on Schedule SDK. Same host: [Lib agent workflows](./lib-agent-workflows.md).

### `AdminApiTemporalHitlTaskAgentLifecycleTests`

System HITL agent authored with Xians.Lib (`EnableTasks` + Review `StartTaskAsync` / `GetResultAsync`). Admin list/get/draft/metadata/action that waiting task; a second Review times out with no action. Another tenant cannot GET the owner's task id. Same host: [Lib agent workflows](./lib-agent-workflows.md). Stub HITL HTTP without Lib is still `AdminApiTemporalScheduleAndTaskTests`.

### `AdminApiTemporalHitlTaskSdkAgentLifecycleTests`

System HITL agent authored with Xians.Lib. Chat `ExecuteAsync` a Review workflow that `StartTaskAsync` / `GetResultAsync` in workflow code, and `TaskCollection` UpdateDraft/UpdateMetadata/PerformAction from an activity and from workflow code (system `TaskActivities` stub). Same host: [Lib agent workflows](./lib-agent-workflows.md). Isolation and timeout remain `AdminApiTemporalHitlTaskAgentLifecycleTests`.

### `AdminApiTemporalHitlTaskConversationAgentLifecycleTests`

System HITL agent authored with Xians.Lib. Chat starts Wait (`CreateAndWaitAsync`) and Forget (fire-and-forget `CreateAsync` with `SurviveParentClose`); `HitlTask.FromWorkflowIdAsync` / `ApproveAsync` completes both. StartTask/GetResult and TaskCollection stay on the other HITL cycles. Same host: [Lib agent workflows](./lib-agent-workflows.md).

### `AdminApiTemporalHitlLastTaskIdAgentLifecycleTests`

System HITL agent authored with Xians.Lib. Chat stamps a HITL workflow id on a supervisor message; `GetLastTaskIdAsync` returns it for that participant and not for another. CreateAndWait / HitlTask stay on the HITL conversation cycle. Same host: [Lib agent workflows](./lib-agent-workflows.md).

### `AdminApiTemporalCrossAgentWorkflowLifecycleTests`

Invoice and Fraud system agents on one Lib host. Invoice chat `ExecuteAsync` / `StartAsync` / `SignalAsync` Fraud Scan and Review by type string. Cross-agent Scan does not inherit Invoice's activation postfix; `activationName=fraud-eu` is required to target Fraud's activation. Missing and deactivated activations fail with typed exceptions before Temporal starts an orphan. Same host: [Lib agent workflows](./lib-agent-workflows.md).

### `AdminApiTemporalActivationSdkAgentLifecycleTests`

Manager and Target system agents on one Lib host. Manager Lifecycle calls `Tenant.Agent(target)` Exists/Create/Activate/status/list/Deactivate from an activity and from workflow code (system `ActivationActivities` stub). Target Heartbeat starts on SDK activate; deactivate cancels it. Another tenant sees the agent but not the owner's `sdk-demo` activation. Same host: [Lib agent workflows](./lib-agent-workflows.md). Mongo-only Admin activation CRUD remains `AdminAgentActivationEndpointsTests`.

### `AdminApiTemporalMetricsAgentLifecycleTests`

System metrics agent authored with Xians.Lib. Chat reports token usage through `context.Metrics` and business outcomes through `XiansContext.Metrics` in a custom workflow. Admin stats/categories read those rows; another tenant and agent see none; DELETE by activation clears them. Same host: [Lib agent workflows](./lib-agent-workflows.md). Mongo-seeded Admin metrics remain `AdminMetricsEndpointsTests`.

### `AdminApiTemporalLoggingAgentLifecycleTests`

System logging agent authored with Xians.Lib. Chat logs through `XiansLogger.GetLogger` in the supervisor activity and through `Workflow.Logger` in a custom workflow. Admin streams/logs read those rows after batched upload; `logLevel=Warning` filters; another tenant and agent do not see the probe token; DELETE by activation clears them. Same host: [Lib agent workflows](./lib-agent-workflows.md). Mongo-seeded Admin logs remain `AdminLogsEndpointsTests`.

### `AdminApiTemporalMessagingSdkAgentLifecycleTests`

System messaging agent authored with Xians.Lib. Covers inbound `OnUserDataMessage` / `SendDataAsync`, handler `SendReasoningAsync` / `SendToolExecAsync` (plus Admin SSE for reasoning), proactive `SendChatAsSupervisorAsync` from a custom workflow, and `GetChatHistoryAsync` topic isolation. Chat `ReplyAsync` and live Chat fan-out stay on Echo. Same host: [Lib agent workflows](./lib-agent-workflows.md).

### `AdminApiTemporalWorkflowFileMessagingAgentLifecycleTests`

System file-from-workflow agent authored with Xians.Lib. Chat starts a custom workflow that calls `XiansContext.Messaging.SendFileAsSupervisorAsync`; history is `fileId` refs only and Admin download returns the generated bytes. Handler file send stays on the Files cycle. Same host: [Lib agent workflows](./lib-agent-workflows.md).

### `AdminApiTemporalTenantScopedAgentLifecycleTests`

Tenant-scoped Lib agent (`IsTemplate = false`). No template deploy: the worker listens on `{tenantId}:{workflowType}` and Admin chat uses that queue. Template/system-queue chat stays on Echo. Same host: [Lib agent workflows](./lib-agent-workflows.md).

### `AdminApiTemporalTenantTemporalClusterAgentLifecycleTests`

Partner tenant assigned a second local Temporal server through `PUT .../temporal-config`. The partner's own activation and a customer's deployment of that template both execute on the partner cluster and are absent from the platform cluster. A customer-owned agent with no override stays on the platform cluster. Same host: [Lib agent workflows](./lib-agent-workflows.md).

## Seeding Temporal tests

Use the Temporal base helpers rather than starting workflows with the Temporal client unless the case is specifically about schedules or HITL (those helpers exist too):

- `SeedTenantAgentAndFlowAsync()` — tenant, agent, built-in flow definition
- `SeedActiveActivationAsync()` — plus an active activation
- `WaitForWorkflowInListAsync` — poll Admin list until visibility catches up
- `CreateAgentScheduleAsync` / `StartHitlTaskAsync` — schedule and HITL seed data

Always pass `participantId` when creating activations that will start workflows.

## Live streams

The Echo cycle asserts the change-stream fan-out on Admin SSE, UserApi SSE (`/api/user/sse/events`), tenant SignalR (`/ws/tenant/chat`), and ChatHub (`/ws/chat`). See [Lib agent workflows](./lib-agent-workflows.md).

## Adding a Temporal test

1. Put the class in `IntegrationTests/AdminApi/` and inherit `AdminApiTemporalIntegrationTestBase`.
2. Annotate with `[Collection(AdminApiTemporalCollection.Name)]` (the base already does; keep it on the concrete class if you copy an existing file).
3. Accept both fixtures in the constructor.
4. Prefer Admin HTTP as the public contract; use `Temporal.Environment.Client` only to seed cluster state the API cannot create.
5. Poll with a short delay (the existing 250 ms / 20-attempt helpers) instead of a single read of Temporal visibility.
6. Keep the test out of this collection if Temporal is not required for the assertion.
