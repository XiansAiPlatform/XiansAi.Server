# Plan for #179 Share an agent as a sharable URL

**Profile:** full · **Spec:** spec.md · **Written:** 2026-11-27

## Summary

The server will store one share on an activation and check it only on requests that say they are a share visit, by carrying the share secret. Requests without the secret keep today's behaviour, so existing Admin API callers are unaffected. On the knowledge, schedule, activation, deployment, and access routes, the `X-On-Behalf-Of` identity may now deny a visitor who has no role in the tenant, but it still never grants anything. That check runs only when the caller opts in with a new `X-Enforce-On-Behalf-Of: true` header, which Studio sends. Clients that do not send it see no change.

## Docs consulted

- `docs/glossary.md` in the home repository, for Tenant, Agent, Activation, Conversation and message, and Participant.
- `docs/coding-standards.md` in the home repository, for tenancy filters and async .NET rules.
- `docs/work-item-log/179/spec.md` in this repository, and the full agreement in agent-studio `docs/work-item-log/179/spec.md`.
- Admin authentication: `XiansAi.Server.Src/Features/AdminApi/Auth/AdminEndpointAuthenticationHandler.cs:143`, `AdminRoleTenantResolver.cs:120`, `AdminOnBehalfOfBinder.cs:10`, `AdminTenantScopeGuard.cs:163`, and `CapabilityAuthorization.cs:63`.
- Routes and data: `AdminMessagingEndpoints.cs:353`, `AdminAgentActivationEndpoints.cs:23`, `AdminAgentAccessEndpoints.cs:334`, `CapabilityActions.cs:626`, `AgentActivation.cs:9`, `Agent.cs:41`, `MessageFileStorage.cs:77`, `SecureEncryptionService.cs:7`, `DomainEventTypes.cs:122`, `mongodb-indexes.yaml:571`, `MongoIndexSynchronizer.cs:115`, `UserRepository.cs:364`, and `ActivationRepository.cs:57`.
- The documented header contract: `XiansAi.Server.Src/docs/admin-api/roles.md:22` and `Features/AdminApi/README.md:314`.
- How Studio calls the server: agent-studio `src/lib/xians/client.ts:239` and `src/lib/xians/on-behalf-of.ts:5`.

## Gap analysis

The signed spec asks the platform to save an audience, optional domains, and one secret on a single activation. The platform must resolve that secret for a signed-in user and admit chat only when the user matches and the activation is active. A visitor admitted only by the link or a domain must not be added to the tenant or to the agent's access lists. That visitor must also be rejected for edits, knowledge, schedules, and access changes. Resetting the link must make the previous secret fail without affecting another activation.

Today the share does not exist. Studio calls the Admin API with one service key on every request (agent-studio `src/lib/xians/client.ts:251`). The server therefore sees the key owner as the caller (`AdminEndpointAuthenticationHandler.cs:166`). The UI user arrives only in `X-On-Behalf-Of`, which today labels audit rows and does not change authorization (`AdminOnBehalfOfBinder.cs:14`). Messaging accepts any `participantId` from a valid key after an activation check (`AdminMessagingEndpoints.cs:449`). Other API callers rely on that for participants who are not Studio users.

Applying a membership rule to every messaging call would break those callers. The share check therefore runs only when a request carries the share secret in a new `X-Share-Secret` header. A header keeps the secret out of query strings and access logs on the GET routes. When the header is present, the server checks that the secret is live and belongs to the route tenant and to the named activation. It also checks that the activation is active and that the participant matches the audience. When the header is absent, nothing changes.

`/listen` creates the conversation thread before streaming (`AdminMessagingEndpoints.cs:418`), so the check runs before that line. `/files/{fileId}` receives only the tenant and the file id (`AdminMessagingEndpoints.cs:564`). On a share visit it must also prove that the file belongs to the visitor, using the existing ownership lookup (`MessageFileStorage.cs:77`) with the `X-On-Behalf-Of` identity.

`DELETE /messages` (`AdminMessagingEndpoints.cs:757`) deletes by agent, activation, participant, and topic (CR4). On a share visit the same admission check runs before anything is deleted. It also requires the `participantId` to equal the `X-On-Behalf-Of` identity, so a visitor deletes only their own topic. Without the header the route is unchanged.

For AC7 and AC12, the knowledge, schedule, activation, deployment, and access routes carry no participant. The only per-user signal is `X-On-Behalf-Of`. Today the header is documented as attribution that "does not change authorization" (`docs/admin-api/roles.md:39`, `Features/AdminApi/README.md:314`). The documented example value is an Auth0 user id (`roles.md:29`), while Studio sends an email. Other API clients may send any label, so denying on the header alone would break them.

A new filter on those route groups therefore runs only when the request also carries `X-Enforce-On-Behalf-Of: true`. When it runs, it takes the identity the binder accepted, looks the user up by user id or by email, and denies the request when the user has no approved role in the route tenant and is not a SysAdmin. An identity the binder rejected as invalid is treated as missing, so an opted-in request without a valid identity is denied. Without the opt-in header the filter does nothing, and it never adds access. This is no weaker than enforcing on every request, because `X-On-Behalf-Of` is itself the key holder's claim. The filter is a second check behind Studio's own route guards, not a control against a hostile key holder.

The resolve route has no tenant in its path. On the API key path a missing tenant falls back to the key's own tenant (`AdminRoleTenantResolver.cs:147` for a SysAdmin key and `:153` for a TenantAdmin key). A SysAdmin key may search every tenant for the secret. A TenantAdmin key may only match activations in its own tenant. New routes in a capability-enforced group are denied unless they declare an action (`CapabilityAuthorization.cs:84`), so each new route gets one.

The secret is 32 random bytes from `RandomNumberGenerator`, written as base64url. It is looked up by its SHA-256 hash. The readable value is stored encrypted with `ISecureEncryptionService` (`SecureEncryptionService.cs:7`), because the signed spec has GET return the current secret. The secret is never logged.

The domain check uses the email Studio sends as the participant, so a first-time visitor needs no `users` record. The existing-access audience needs the `users` record for tenant roles and the `agents` lists for explicit grants. A user who is not in `users` therefore does not match existing access.

**Confidence:** high, **Assumed:** Studio sends `X-Share-Secret` on every messaging call of a share visit, sends the visitor's email as `participantId` and as `X-On-Behalf-Of`, and sends `X-Enforce-On-Behalf-Of: true` on every Admin API call made for a signed-in user, **Not verified:** whether the public docs in XiansAi.Docs describe `X-On-Behalf-Of`, since that repository is not cloned

## Impact

| Affected | Effect | Severity | Mitigation | Traced by |
|---|---|---|---|---|
| Existing Admin API messaging callers | No change. The share check runs only when `X-Share-Secret` is present. | low | A test sends without the header as a participant who is not in the tenant and expects today's result. | `AdminMessagingEndpoints.cs:440` |
| Share visitors | A matching visitor can send, read, listen, download their own files, and delete their own topics. Anyone else is denied before a thread is created or a message is deleted. | high | The check runs before `CreateOrGetThreadIdAsync`, before `ProcessIncomingMessage`, and before the delete. A delete through the share needs `participantId` to equal the `X-On-Behalf-Of` identity. | `AdminMessagingEndpoints.cs:418`, `:497`, `:757` |
| Knowledge, schedule, activation, deployment, and access routes | An opted-in request whose `X-On-Behalf-Of` user has no role in the tenant is denied. Members, SysAdmins, and every request without `X-Enforce-On-Behalf-Of: true` are unchanged. | medium | The filter only denies and only runs on opt-in. One `users` read happens per opted-in request. | `AdminOnBehalfOfBinder.cs:33`, search for `MapGroup` in `Features/AdminApi/Endpoints` |
| Existing Admin API clients that send `X-On-Behalf-Of` | No change. They do not send the opt-in header, so labels, Auth0 ids, and emails of users outside the tenant keep working as attribution. | low | A test sends a non-member label without the opt-in header to each filtered group and expects today's result. | `docs/admin-api/roles.md:29`, `Features/AdminApi/README.md:77` |
| `X-On-Behalf-Of` contract | Unchanged for existing clients. With the new opt-in header, it can deny on those routes. It still cannot grant. | low | `roles.md`, the binder's doc comment, and the design note describe the opt-in rule. | `AdminOnBehalfOfBinder.cs:14`, `docs/admin-api/roles.md:39` |
| Rollout order | A new Studio talking to an old server gets 404 on the share routes, and the old server ignores the new headers. | low | Deploy the server first. The Studio plan turns the share UI off when the share routes return 404. | agent-studio `src/lib/xians/client.ts:239` |
| Stored activations | New optional fields on the existing document. Old documents have no share, which means sharing is off. | low | `BsonIgnoreExtraElements` is already on `AgentActivation`. | `AgentActivation.cs:9` |
| Agent access lists and users | Read only. No new grant and no new tenant role. | medium | The share service never writes to `agents` or `users`. | `Agent.cs:41`, `UserRepository.cs:81` |
| Query cost | Each new lookup uses an index. Share lookup uses the new `share.secret_hash` index. The activation name check uses `tenant_id_1_name_1_agent_name_1_participant_id_1`. User roles use `user_id_1` and `email_1`, and grants use `agents` `name_1_tenant_1`. The deny filter adds one indexed `users` read per opted-in call. | low | The deny filter reads `users` only on opted-in API key calls, and on the filtered groups only. Messaging is not filtered. | `mongodb-indexes.yaml:571`, `UserRepository.cs:364`, `ActivationRepository.cs:57` |
| Audit trail and webhooks | Saving, resetting, or turning off a share writes an audit row and a webhook event, as access-list changes do. | low | Reuse the access-list emit pattern. The event never carries the secret. | `AdminAgentAccessEndpoints.cs:334`, `DomainEventTypes.cs:122` |

## Change plan

| Category | Files | Change | Breaking | Risk | Rollback |
|---|---|---|---|---|---|
| Data model | `XiansAi.Server.Src/Shared/Data/Models/AgentActivation.cs`, `XiansAi.Server.Src/Shared/Repositories/ActivationRepository.cs`, `XiansAi.Server.Src/mongodb-indexes.yaml` | Add an optional `share` on the activation: audience (`signed-in`, `email-domain`, or `existing-access`), domains, enabled, `secret_hash`, encrypted secret, and updated-at. Add repository methods to find by `share.secret_hash` and to update the share. Add a sparse, non-unique index on `"share.secret_hash"` beside the `activations` indexes at line 571. Uniqueness is not needed with 256-bit secrets. Building a unique index on a populated collection can fail on some MongoDB-compatible hosts, and the synchroniser only logs a failed build (`MongoIndexSynchronizer.cs:115`). No other index changes: every other new lookup is already covered. | no | If the index build failed, share lookups would scan `activations`. | Leave the fields and the index. The previous binary ignores both. |
| Public contracts | `XiansAi.Server.Src/Features/AdminApi/Endpoints/AdminActivationShareEndpoints.cs`, `AdminApiConfiguration.cs`, `AdminMessagingEndpoints.cs`, `XiansAi.Server.Src/Features/AdminApi/Auth/CapabilityActions.cs`, `XiansAi.Server.Src/Shared/Data/Models/DomainEventTypes.cs` | Add `GET`, `PUT`, and `POST .../share/reset` under `/api/v1/admin/tenants/{tenantId}/agentActivations/{activationId}/share`, with `TenantRouteScopeFilter` and `EnforceCapabilities`. Add `POST /api/v1/admin/shares/resolve` with `EnforceCapabilities` and no tenant route filter. Accept an optional `X-Enforce-On-Behalf-Of` header on the filtered groups. Accept an optional `X-Share-Secret` header on messaging send, send/file, listen, history, topics, unread, files, and `DELETE /messages`. Add capability actions for share get, update, reset, and resolve for TenantAdmin, matching `TenantAgentAccessAccess` at `CapabilityActions.cs:626`. Add an `activation.share.changed` event type. | no | A route without an action is denied by default, which would show up as a 403 in tests. | Remove the new routes, actions, and event. Messaging ignores a header nobody reads. |
| Temporal workflows | Not applicable, the share check finishes before the existing message path. Workflow code is unchanged. | | | | |
| Config and secrets | Not applicable, the share secret is generated per activation and encrypted with the existing `ISecureEncryptionService`. No new setting or vault entry. | | | | |
| Security and tenancy | `XiansAi.Server.Src/Shared/Services/ActivationShareService.cs`, `XiansAi.Server.Src/Features/AdminApi/Auth/ShareVisitorDenyFilter.cs`, `AdminOnBehalfOfBinder.cs`, and the knowledge, schedule, activation, deployment, and access endpoint files | The share service saves, resets, resolves, and admits. Writes check that the activation's `tenant_id` is the route tenant. Resolve returns only tenant id, agent name, activation name, and active, or a denial with none of them (CR3). A TenantAdmin key only matches its own tenant. The deny filter goes on the knowledge, schedule, activation write, deployment write, and access groups. It runs only when `X-Enforce-On-Behalf-Of: true` is present. It then looks the user up by user id or email, and denies when there is no valid identity or when the user has no approved role in the route tenant and is not a SysAdmin. `docs/admin-api/roles.md` gains the opt-in rule. | no | A route group left without the filter would let a visitor through on that group. A Studio call that forgets the opt-in header skips the check. | Remove the filter from the groups. Without the filter, behaviour returns to today's. |
| Tests | `XiansAi.Server.Tests/UnitTests/Shared/Services/ActivationShareServiceTests.cs`, `XiansAi.Server.Tests/UnitTests/Features/AdminApi/Auth/ShareVisitorDenyFilterTests.cs`, `XiansAi.Server.Tests/IntegrationTests/AdminApi/AdminActivationShareEndpointsTests.cs`, `XiansAi.Server.Tests/IntegrationTests/AdminApi/AdminMessagingEndpointsTests.cs` | Unit tests for audience match, domain comparison, reset, and the deny filter. Integration tests for the new routes, for messaging with and without the header, for listen creating no thread on a denial, and for files ownership. | no | Integration tests reuse the harness in `AdminMessagingEndpointsTests.cs`. | Delete the new tests and revert the added cases. |
| Docs | `docs/design/179-activation-share.md` | A short note in the style of `docs/design/517-automated-agent-testing.md`. It covers the four new routes, the `X-Share-Secret` and `X-Enforce-On-Behalf-Of` headers, the five collections, and the opt-in, deny-only use of `X-On-Behalf-Of`. | no | None beyond the note drifting from the code. | Delete the note. |

## Diagrams

### Share on the activation

The new type is the share embedded on the activation document. Existing activation fields stay as they are.

```mermaid
classDiagram
  class AgentActivation {
    string TenantId
    string AgentName
    string Name
    bool Active
  }
  class ActivationShare {
    string Audience
    list Domains
    bool Enabled
    string SecretHash
    string EncryptedSecret
  }
  AgentActivation --> ActivationShare : share
  class ActivationShare:::changed
```

### Resolving a secret

Studio calls the new resolve route. The server finds the share by the secret's hash, limited to the key's tenant unless the key is SysAdmin. It returns either the activation identity, including its tenant id, or a denial. Studio needs the tenant id to call the messaging routes for a visitor who has no tenant cookie (CR3).

```mermaid
sequenceDiagram
  participant Studio
  participant Resolve as POST /shares/resolve
  participant Activations as activations
  participant Users as users and agents
  Studio->>Resolve: secret and visitor email
  Resolve->>Activations: find by secret hash, tenant scoped
  opt audience is existing access
    Resolve->>Users: tenant roles and grants
  end
  alt live, matches, and in scope
    Resolve-->>Studio: tenant id, agent, activation, active
  else
    Resolve-->>Studio: denial
  end
```

### Messaging on a share visit

The share check is new and runs only when the request carries `X-Share-Secret`. A request without it takes the existing path unchanged.

```mermaid
sequenceDiagram
  participant Studio
  participant Msg as messaging route
  participant Share as ActivationShareService
  participant Conv as conversation_thread and message
  Studio->>Msg: tenant, activation, participant, optional X-Share-Secret
  alt no X-Share-Secret
    Msg->>Conv: existing path
  else secret present
    Msg->>Share: admit or deny
    alt admitted
      Msg->>Conv: existing path
    else denied
      Msg-->>Studio: 403, no thread
    end
  end
```

### Deny filter on other admin routes

The filter is new. It can only deny, and it does nothing unless the caller opts in.

```mermaid
flowchart TD
  A[Admin request on a filtered group] --> O{X-Enforce-On-Behalf-Of true?}
  O -- no --> P[Continue as today]
  O -- yes --> B{Valid X-On-Behalf-Of?}
  B -- no --> D
  B -- yes --> C{SysAdmin or approved role in route tenant, by user id or email?}
  C -- yes --> P
  C -- no --> D[403]
  class D changed
```

## Test cases

| Case | Covers | Type | Steps | Expected |
|---|---|---|---|---|
| Domain match is exact and case-insensitive | AC3 | unit | Save domains `acme.com`. Admit `a@acme.com`, `a@ACME.com`, and `a@sub.acme.com` with the share secret. | The first two are admitted. The subdomain is denied. |
| Existing access | AC4 | unit | Audience `existing-access`. Admit a tenant participant, a user on `read_access`, a stranger, and an email not in `users`. | The participant and the grant holder are admitted. The other two are denied and gain no grant. |
| Reset and turn off | AC5 | integration | Save a share, reset it, and resolve the old and new secrets. Turn sharing off and resolve again. Resolve another activation's secret throughout. | The old secret is denied after reset. Everything is denied after turning off. The other activation still resolves. |
| Visitor is denied on other routes | AC7, AC12 | integration | With `X-Enforce-On-Behalf-Of: true`, send `X-On-Behalf-Of` for a user with no role in the tenant to a knowledge read, a schedule call, an activation update, a deployment write, and an access-list write. | Each call returns 403. |
| Deny filter leaves others alone | AC7, AC12 | unit | Run the filter opted in with a tenant member named by email, a tenant member named by user id, and a SysAdmin. Run it opted in with an invalid identity. | The first three continue. The invalid identity is denied. |
| Existing clients are unchanged | AC7, AC12 | integration | Without the opt-in header, send `X-On-Behalf-Of` as a free-text label and as the email of a user outside the tenant to each filtered group. | Each result matches today's behaviour. |
| Round trip and audit | AC8 | integration | PUT a share, then GET it in a separate call. | Audience, domains, enabled, and secret match. One audit row and one `activation.share.changed` event exist, and neither contains the secret. `agents` access lists are unchanged. |
| Resolve | AC9 | integration | Resolve as a matching user, as a non-matching user, with sharing off, with an unknown secret, and with a TenantAdmin key against another tenant's secret. | Only the matching user in scope gets tenant id, agent name, activation name, and active. The rest get a denial and no tenant data. |
| Admitted chat | AC10 | integration | With the share secret, send, read history, and listen as a matching user on an active activation, then download their own file and delete their own topic. | All succeed, and only that visitor's messages in that topic are deleted. The user has no new tenant role and no new access-list entry. |
| Denied chat | AC11 | integration | With the share secret, send and listen as a non-matching user, as a matching user on an inactive activation, and with activation A's secret on activation B. Download another participant's file. Delete as a non-matching user, and delete with a `participantId` that is not the `X-On-Behalf-Of` identity. | All return 403. No `conversation_thread` is created, and no message is deleted. |
| Cross-tenant share calls | AC13 | integration | Call share GET, PUT, and reset with a route tenant that is not the activation's tenant. | Each is rejected. |
| Callers without the header are unchanged | AC10, AC11 | integration | Send and delete without `X-Share-Secret` as a participant who is not in the tenant. | The result matches today's behaviour. |

## Developer notes

Revised on 2026-11-27 after the review. You chose to let `X-On-Behalf-Of` deny but never grant on the other admin routes, and to run the share check only when a request carries the share secret. The second choice narrows AC10 and AC11, so it is recorded as CR1 in both specs. Both specs are signed again with CR1.

Updated on 2026-11-28. You chose a sparse, non-unique index on `share.secret_hash`, recorded in `log.md`. The Data model row and a new Query cost row in Impact carry it. CR2 in the agent-studio spec adds Studio criteria only, so this plan does not change for it.

Updated on 2026-11-28 after you asked whether existing API clients would break. As first planned, the deny filter would have rejected any client that sends `X-On-Behalf-Of` as a label or as a user outside the tenant, and the header is documented as not changing authorization. The filter now runs only on the new `X-Enforce-On-Behalf-Of: true` opt-in, which Studio sends. This matches CR1 as signed: the identity Studio sends can deny and never grants, and other callers stay unchanged. Neither spec changes. The lookup now matches by user id or email, and the plan adds a test that existing clients are unchanged and a rollout row (server first).

Corrected on 2026-11-28 for CR3. A successful resolve now also returns the tenant id, in the Security and tenancy row, the resolve diagram, and the Resolve test. A denial still returns no tenant id.

Corrected on 2026-11-28 for CR4. `DELETE /messages` accepts `X-Share-Secret` and runs the same admission check, and it also requires `participantId` to match the `X-On-Behalf-Of` identity. This is in the Gap analysis, the Share visitors row, Public contracts, and the Admitted chat, Denied chat, and unchanged-caller tests.
