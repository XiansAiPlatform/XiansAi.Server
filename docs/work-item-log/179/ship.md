<!-- Committed to the repo and kept for audit. Never paste secrets, tenant data or personal data; describe them
     instead. Guidance sits in comments; the agent writes under the headings and leaves no {{placeholder}} behind.
     Follow the "Writing" rule in AGENTS.md. Signing this file is the developer's consent to the hand-off below. -->
# Ship for #179 Share an agent as a sharable URL

**Profile:** full · **Spec:** spec.md · **Written:** 2026-11-27

## Summary
<!-- Two or three sentences on what was built and how it was verified. -->
The platform side of share links: an activation can carry a share (audience, domains, on or off, and a secret kept only as a hash and ciphertext), owners and Tenant Admins manage it through new Admin API routes, and Studio resolves a secret for a signed-in visitor. Messaging calls that carry `X-Share-Secret` are admitted only for that visitor on that activation, and callers that send `X-Enforce-On-Behalf-Of: true` get management routes denied for users with no role in the tenant. Clients that send neither header behave as before. Verified with new unit and integration tests and the full non-Temporal suite. A later full `dotnet test` failed two unrelated tests during host teardown. Under `WebApplicationFactory`, `Program.Main` still runs `app.RunAsync()`, so the factory and `RunAsync` both stop the host, and one stop can dispose a hosted service before the other one reaches it. `AppMessageRouterService` and `BackgroundTaskService` now never dispose their token sources or semaphore, so a late stop is safe, and unit tests cover it.

**Differences from the signed plan.** `plan.md` is left as signed, and these are the differences. The opt-in deny filter covers whole management groups, reads included, where the plan said writes. It also covers ownership and health checks, which the plan did not list. An opted-in call costs up to two indexed `users` reads (by user id, then by email), where the plan counted one. With `X-Share-Secret`, the messaging group admits only the share-visit routes by endpoint name, which the plan did not spell out. The filter tests are in `ShareFiltersTests.cs`, not `ShareVisitorDenyFilterTests.cs`. The test factory's mock `ITenantContext` now records `OnBehalfOf`, so the filters can read back what the binder wrote. The shutdown fix in `AppMessageRouterService` and `BackgroundTaskService` is also in this change. It is outside the share plan. A full test run hit it while tearing down, and leaving it would keep failing unrelated tests.


## Verification
<!-- One row per check actually run, with the command and the result. Add a row for any check that could not be
     run, with why in the Result cell. For a bug: the regression test before the fix (failing) and after (passing). -->
| Check | Command | Result |
|---|---|---|
| Build | `dotnet build XiansAi.Server.Tests` | Succeeded, no new warnings |
| Share and messaging tests | `dotnet test --filter "FullyQualifiedName~ActivationShare\|FullyQualifiedName~ShareFilters\|FullyQualifiedName~AdminMessaging"` | 105 passed after the round 2 fixes |
| Full suite without Temporal | `dotnet test --filter "FullyQualifiedName!~Temporal"` | 2,133 passed, 0 failed |
| Full suite, before the shutdown fix | `dotnet test` | 2,248 passed, 2 failed. Both failures were `ObjectDisposedException` in `AppMessageRouterService.StopAsync` during host teardown, after the test body had passed: `GetVersions_WithValidNameAndAgent_ReturnsAllVersions` and `ShareVisit_ForInactiveActivation_IsDenied` |
| Router shutdown | `dotnet test --filter "FullyQualifiedName~AppMessageRouterServiceTests"` | Before the fix, `DisposeThenStop_DoesNotThrow` and `StopThenDispose_CanRepeat` failed with `ObjectDisposedException`. After the fix, they pass |
| Background task shutdown | `dotnet test --filter "FullyQualifiedName~BackgroundTaskServiceShutdownTests"` | Before the fix, `StoppedAsync_DrainTimeout_AfterDispose_DoesNotThrow` and `WaitForCompletionAsync_AfterDispose_DoesNotThrow` failed with `ObjectDisposedException`. After the fix, 6 passed |
| Shutdown and background task tests together | `dotnet test --filter "FullyQualifiedName~BackgroundTaskServiceShutdownTests\|FullyQualifiedName~AppMessageRouterServiceTests\|FullyQualifiedName~BackgroundTask"` | 21 passed |
| The two classes that failed | `dotnet test --filter "FullyQualifiedName~KnowledgeEndpointsTests\|FullyQualifiedName~AdminActivationShareEndpointsTests"` | 58 passed, no teardown errors |
| Existing health-check tests | `dotnet test --filter "FullyQualifiedName~HealthCheck&FullyQualifiedName~Integration"` | 22 passed after adding the deny filter to those groups |
| Temporal tests | not run | Need a Temporal server. No workflow or activity code changed |
| Full suite after the shutdown fix | not re-run | The two failures above came from the double stop, now covered by unit tests, and both classes pass. A full run takes about 35 minutes |
| Cross-repo manual run | not run yet | Studio against this branch, end to end, is still to do before merge |

Diff shown to the developer on: 2026-11-28

## Review rounds
<!-- Each review appends a round here; earlier rounds are never rewritten. The lenses are printed by `xians-dlc lenses`.
     Fill in the Resolution column before the next round.

     ### Round 1, <date>
     **Verdict:** pass | review needed | fail

     | Lens | Finding | Severity | Resolution |
     |---|---|---|---|

     **Log check:** no secrets or personal data in the log folder.
     **Scope check:** the diff matches the plan, or what went beyond it and why.
-->

### Round 1, 2026-11-28
**Verdict:** review needed

There are no high findings. Four medium findings need a fix or a written justification before the hand-off. The Temporal determinism lens is clean, because no workflow or activity code changed and the share check finishes before the existing message path. Several things are done well. Both filters do nothing and touch no database when their header is absent, and unit tests prove it (`XiansAi.Server.Tests/UnitTests/Features/AdminApi/Auth/ShareFiltersTests.cs:87` and `:166`). `ShareVisitorDenyFilter` can only return the next delegate or a 403, so it can never grant. The secret is 32 bytes from `RandomNumberGenerator`, is looked up only by its SHA-256 hash, and is kept readable only as ciphertext, and an integration test checks that the raw document never holds the plain secret (`AdminActivationShareEndpointsTests.cs:91`). The secret is never compared in code, only matched by hash through the index, so there is no timing oracle to worry about. Resolve is tenant-safe: a TenantAdmin key is pinned to its own tenant (`AdminRoleTenantResolver.cs:153`), and `FindLiveShareAsync` checks the tenant again even after the repository filter, which also covers an empty scope (`ActivationShareService.cs:266`). The sparse, non-unique `share_secret_hash_1` index is declared at `XiansAi.Server.Src/mongodb-indexes.yaml:603`. Participant matching is consistent, because the filter lowercases the visitor, compares case-insensitively, and the handlers and file storage use the same lowercased id.

| Lens | Finding | Severity | Resolution |
|---|---|---|---|
| Security | The admission filter admits messaging routes whose target it never checks. For any route without a send body it reads `agentName`, `activationName` and `participantId` from the query string (`XiansAi.Server.Src/Features/AdminApi/Auth/ShareSecretAdmissionFilter.cs:53` and `:85`). But `POST /threads/{threadId}/read` acts on the route's `threadId` (`AdminMessagingEndpoints.cs:739`), and `DELETE /agents/{agentName}/activation/{activationId}` deletes every participant's messages for the activation in the route (`AdminMessagingEndpoints.cs:812`). A request with a valid secret and matching query parameters is admitted, and the handler then acts on a target the filter never saw. This gives no more than the key already has without the header, but it breaks the promise that a share visitor only deletes their own topic. Fix: when `X-Share-Secret` is present, admit only the endpoints a share visit uses (listen, send, send/file, history, topics, unread, files, and `DeleteMessagesByTopicForAdminApi`), keyed on endpoint name or metadata, and deny every other route. If Studio's share page needs mark-read, add a check that the thread belongs to the visitor. Add a test for each of the two routes. | medium | Fixed. With the header, only the six share-visit endpoints and the file download are reachable, keyed on endpoint name (`ShareSecretAdmissionFilter.cs:25`). Unread is left out because the share page does not use it. Tests: `ShareFiltersTests.cs:265` and `AdminActivationShareEndpointsTests.cs:279`, which also check that nothing was deleted. |
| Security | AC7 lists access-management and settings actions, but two groups that carry them have no `ShareVisitorDenyFilter`. Ownership transfer is under `AdminOwnershipEndpoints.cs:38`, and activation health checks are under `AdminHealthCheckEndpoints.cs:21`. An opted-in request for a share-only visitor still reaches both. Fix: add the filter to both groups, or record in `plan.md` why they are out of scope and that Studio's guard covers them. | medium | Fixed. The filter is on the ownership group (`AdminOwnershipEndpoints.cs:42`) and both health-check groups (`AdminHealthCheckEndpoints.cs:25` and `:200`). |
| Tests | The AC7 and AC12 integration coverage only calls the activation list GET (`XiansAi.Server.Tests/IntegrationTests/AdminApi/AdminActivationShareEndpointsTests.cs:193` and `:205`). The plan asked for a knowledge read, a schedule call, an activation update, a deployment write and an access-list write, each opted in, plus the "existing clients are unchanged" check on every filtered group. Fix: a theory over those five calls, run once with and once without `X-Enforce-On-Behalf-Of: true` for a non-member. | medium | Fixed. A theory runs eight management reads, one per filtered group, with and without the opt-in for a non-member (`AdminActivationShareEndpointsTests.cs:337`), and an opted-in share write is denied and stores nothing (`:357`). The filter sits on the group, so one route per group covers its writes too. |
| Tests | The AC10 and AC11 messaging coverage over HTTP is thin. Only an admitted history call, a denied history for another participant, a denied topics call on an inactive activation, and a denied delete exist. Missing are: an admitted `/send` that creates a conversation, a denied `/send` and `/listen` that create no `conversation_thread` (named in the plan), an admitted delete of the visitor's own topic, activation A's secret used on activation B, another participant's file download, and a send or delete without the header from a participant outside the tenant. No test asserts that the visitor gains no tenant role and no access-list entry. Fix: add these cases to `AdminActivationShareEndpointsTests.cs`, checking the `conversation_thread` count on each denial. | medium | Mostly fixed. Added: own-topic delete removes only the visitor's messages (`:234`), A's secret on B is denied (`:249`), denied send and listen create no `conversation_thread` (`:261`), and the visit grants no user record or access entry (`:295`). An admitted `/send` needs Temporal and is left to the manual run. Another participant's file is covered by the unit test at `ShareFiltersTests.cs` (`Admission_FileDownload_RequiresVisitorsOwnFile`). |
| Security | A file download is admitted when the secret is live anywhere in the tenant and the visitor matches the audience (`ShareSecretAdmissionFilter.cs:43`, `ActivationShareService.cs:217`). It does not check that the activation is active, so a visitor can still download their own files after the activation is deactivated, which AC11 says should be denied for reads. Ownership still limits this to the visitor's own files. Fix: have `AdmitVisitorAsync` also require the activation to be active, or record the exception in the plan. | low | Fixed. `AdmitVisitorAsync` now requires an active activation (`ActivationShareService.cs:218`), with a unit test. |
| Security | Resolve takes the visitor from the request body (`AdminActivationShareEndpoints.cs:104`) and never compares it with `X-On-Behalf-Of`, while the admission filter uses only `X-On-Behalf-Of`. Fix: when `OnBehalfOf` is set, require it to equal `Visitor` case-insensitively, so Studio cannot resolve for one identity and chat as another by mistake. | low | Fixed. Resolve returns 403 when `X-On-Behalf-Of` is set and differs from the visitor (`AdminActivationShareEndpoints.cs:102`), with a test at `AdminActivationShareEndpointsTests.cs:310`. |
| Security | The `[MaxLength]` and `[StringLength]` attributes on the share request models (`AdminActivationShareEndpoints.cs:22`, `:31` and `:36`) are not enforced, because no minimal API validation is registered in the server. `NormalizeDomains` runs the domain regex over every entry before it checks the count (`ActivationShareService.cs:230`). Fix: reject when the raw list is longer than `MaxDomains` before the loop, and cap `Visitor` length in the service. | low | Fixed. The raw list is counted before the loop (`ActivationShareService.cs:238`), and an overlong visitor never matches (`:281`). |
| Performance | The deny filter now runs on whole groups, reads included, and each opted-in call does up to two `users` reads, by user id and then by email (`ShareVisitorDenyFilter.cs:43`, `UserRepository.cs:364`). The plan counted one read on writes. Both reads are indexed (`user_id_1`, `email_1`), so the cost is small. Fix: use the role cache the resolver already uses, or record the per-read cost in the plan's Query cost row. | low | Accepted. Up to two indexed `users` reads per opted-in management call is small next to the handlers behind it. A role cache is a possible follow-up. |
| Performance | `SecretHash` and `EncryptedSecret` have no `[BsonIgnoreIfNull]` (`XiansAi.Server.Src/Shared/Data/Models/ActivationShare.cs:40` and `:43`), and turning sharing off sets them to null (`ActivationShareService.cs:157`). A sparse index still indexes an explicit null, so every turned-off share stays in the index. Fix: add `[BsonIgnoreIfNull]` to both fields. | low | Fixed. Both fields carry `[BsonIgnoreIfNull]`, so a turned-off share drops out of the sparse index. |
| Code quality | The new async repository and service methods take no `CancellationToken` (`ActivationRepository.cs:170` and `:183`, `ActivationShareService.cs:35` to `:55`), although both filters have `HttpContext.RequestAborted` to pass. The neighbouring repository methods follow the same older pattern, so this can be a follow-up. Fix: add an optional token and forward it to the Mongo calls. | low | Deferred to a follow-up, to match the neighbouring repository methods in one change. |
| Code quality | "Approved role in the tenant" is written twice with different rules: any role in `ShareVisitorDenyFilter.cs:54` and four named roles in `ActivationShareService.cs:296`. The tenant is compared case-insensitively there but case-sensitively in `LoadInTenantAsync` and `FindLiveShareAsync`. Fix: one shared helper with one comparison rule, so the two checks cannot drift apart. | low | Kept apart on purpose. The deny filter asks "is this a member at all", while the existing-access audience asks a narrower question, and a comment now says so (`ActivationShareService.cs:298`). Activation tenant ids are compared exactly, as they are stored, and role entries case-insensitively, as the existing role code does. |
| Code quality | `ToView` decrypts the stored secret without a guard (`ActivationShareService.cs:371`). If the encryption key changes, every share GET returns 500 until someone resets the link, and the reset path also calls `ToView`. Fix: catch the decrypt failure, log a warning without the value, and return the view with a null secret so the owner can reset. | low | Fixed. A decrypt failure logs a warning without the value and returns the view with no secret, so the owner can reset (`ActivationShareService.cs:388`), with a unit test. |
| Tests | `Write_ForActivationInAnotherTenant_IsRejected` accepts either 404 or 403 (`AdminActivationShareEndpointsTests.cs:141`), so it can pass on `TenantRouteScopeFilter` without reaching the service's own tenant check. GET and reset across tenants are not tested over HTTP. AC8's audit row and `activation.share.changed` event, with no secret in either, are not asserted either. Fix: assert the exact status for the test key's role, add GET and reset cases, and check the audit row and event payload in the round-trip test. | low | Partly fixed. The test now expects exactly 404 for the SysAdmin test key and adds GET and reset across tenants (`AdminActivationShareEndpointsTests.cs:132`). The audit row is not asserted. The event payload is built in `SaveAsync` from named fields and has no secret field. |

**Log check:** no secrets, tokens or tenant data in `docs/work-item-log/179/`. The only addresses are examples on `acme.com` in the plan's test table, and `log.md` records only the index decision.
**Scope check:** the diff matches the plan apart from the three known deviations. First, the deny filter covers whole management groups, reads included, where the plan said writes. That is a safe direction, but it costs a `users` read on every opted-in read (see the performance finding). Second, the admission filter covers the whole messaging group, which is how the two unchecked routes in the first security finding were admitted. Third, the test factory's mock `ITenantContext` gained a tracked `OnBehalfOf` property (`XiansAi.Server.Tests/TestUtils/XiansAiWebApplicationFactory.cs:205`), which is test-only. `XiansAi.Server.Src/Features/AdminApi/README.md` also gained one sentence pointing to `roles.md`, which fits the plan's docs intent. The first two deviations should be written into `plan.md`. The clone has no `AGENTS.md`, so this review used only the home's coding standards.

### Round 2, 2026-11-28
**Verdict:** pass

Every Round 1 resolution marked as fixed is true in the code. The allow-list holds six names (`ShareSecretAdmissionFilter.cs:25`) plus the file download (`:22`), and each one matches a `.WithName` in `AdminMessagingEndpoints.cs` exactly (`:436`, `:501`, `:560`, `:578`, `:625`, `:732` and `:805`). All ten messaging routes carry a name, and a route with no name is denied, because a null name fails the set check at `ShareSecretAdmissionFilter.cs:72`. The deny filter is on the ownership group (`AdminOwnershipEndpoints.cs:42`) and on both health-check groups (`AdminHealthCheckEndpoints.cs:25` and `:200`). `AdmitVisitorAsync` checks that the activation is active (`ActivationShareService.cs:225`). The domain count is checked before the loop (`:238`), an overlong visitor never matches (`:281`), and a decrypt failure logs a warning and returns no secret (`:381`). Both secret fields carry `[BsonIgnoreIfNull]` (`ActivationShare.cs:41` and `:45`). The resolve check at `AdminActivationShareEndpoints.cs:103` cannot break Studio. `AdminOnBehalfOfBinder` never looks up a user. It stores the sanitized header string itself, which is the value trimmed, with whitespace collapsed and normalized to NFC (`AdminOnBehalfOfBinder.cs:50` and `:61`). So an existing user's email is never swapped for their user id, and when Studio sends the same email in the header and the body, the case-insensitive comparison matches. The build has no warnings. The share tests ran 79: 78 passed, and one health-check theory case failed only on the known `AppMessageRouterService.StopAsync` teardown race after its body had passed. The Temporal determinism lens is clean, because no workflow or activity code changed. Two things are done well. The allow-list fails closed, because a misspelled or missing name can only deny. The new integration tests check stored state after each denial, as well as the status code.

| Lens | Finding | Severity | Resolution |
|---|---|---|---|
| Tests | The `deleteActivation` case of `ShareVisit_RoutesOutsideAVisit_AreDenied` puts `activation.Id` in the route (`AdminActivationShareEndpointsTests.cs:288`). The handler treats that segment as the activation name (`AdminMessagingEndpoints.cs:809`), so without the filter it would match no workflow and delete nothing. The "nothing deleted" assertion at `:291` would then pass either way, and only the 403 assertion proves the filter works. Fix: put `activation.Name` in the route, so the seeded message would really be deleted if the filter let the request through. | low | Fixed. The route now uses `activation.Name`, so the seeded message would be deleted if the filter let the request through. |
| Tests | No test guards the allow-list names against the registered endpoints. Over HTTP, only history and delete-by-topic are admitted on a share visit. Send, send file, listen and topics are only tested as denials, and the unit helper always sets the endpoint name it is given (`ShareFiltersTests.cs:61`). If one of those routes is renamed later, the filter quietly denies it and Studio's share page breaks with no failing test. The branch for a route with no name (`ShareSecretAdmissionFilter.cs:72`) is not tested either. Fix: add a test that reads `EndpointDataSource` from the factory and asserts that every name in `ShareVisitEndpoints`, plus `FileDownloadEndpoint`, is registered under `/messaging`. Also add a unit case with no `EndpointNameMetadata` that expects a 403. | low | Fixed. `ShareVisitEndpointNames_AreAllRegisteredMessagingRoutes` reads `EndpointDataSource` and checks every allowed name, and `Admission_RouteWithoutEndpointName_IsDenied` covers a route with no name. |
| Tests | Resolve is tested with no `X-On-Behalf-Of` header (`AdminActivationShareEndpointsTests.cs:81`) and with a different identity (`:310`). Studio's real path, where the header matches the visitor, is not tested. Fix: add a case where `X-On-Behalf-Of` is the visitor in different letter case and expect 200. | low | Fixed. `Resolve_ForTheOnBehalfOfVisitor_InAnyCase_Succeeds` sends the visitor in upper case in `X-On-Behalf-Of` and expects 200. |
| Security | A visitor whose email has a character the binder's pattern rejects, such as an apostrophe, gets no `OnBehalfOf` (`AdminOnBehalfOfBinder.cs:51`). Resolve then skips its identity check and succeeds (`AdminActivationShareEndpoints.cs:103`), but every messaging call is denied for lack of an identity (`ShareSecretAdmissionFilter.cs:50`). Studio would show the conversation and then fail on the first call. This grants nothing extra. Fix: when the caller is a user API key and `X-On-Behalf-Of` was sent but rejected, have resolve deny too. Or record in the spec that such addresses are not supported. | low | Fixed. For a user API key, resolve now returns 403 when `X-On-Behalf-Of` was sent but the binder rejected it (`AdminActivationShareEndpoints.cs`), so Studio shows the unavailable page instead of a chat that fails on its first call. |
| Performance | Clean. The only new work is a HashSet lookup on the endpoint name and an earlier count check on the domains. | none | |
| Code quality | Clean. The new code follows the surrounding patterns. The Round 1 cancellation-token and shared-role-helper findings stay deferred or kept apart, as their resolutions say. | none | |
| Temporal determinism | Clean. No workflow or activity code changed. | none | |

**Log check:** no secrets, tokens, tenant data or personal data in `docs/work-item-log/179/`. The addresses are examples on `example.com` and `acme.com`, and `log.md` records only the index decision and the Round 1 summary.
**Scope check:** the code changes since Round 1 match the Round 1 resolutions and add nothing else. `plan.md` still does not record the deviations that Round 1 asked to write down. Its security row at `plan.md:66` still says the deny filter covers "activation write" and "deployment write" and leaves out ownership and health checks. Its query cost row (`:55`) counts one `users` read where there can be two. It does not mention the endpoint-name allow-list on messaging. Its tests row (`:67`) names `ShareVisitorDenyFilterTests.cs`, but the file is `ShareFiltersTests.cs`. The ship Summary and PR body describe the real behaviour, so a reviewer is not misled. Still, the plan should be brought up to date, or the gap noted in the Developer notes, before the hand-off.

### Round 3, 2026-11-29
**Verdict:** pass

This round covers only the shutdown fix added after Round 2. `WebApplicationFactory` resolves the host with `stopApplication: false`, so `Program.Main` keeps running `app.RunAsync()` (`Program.cs:72`). When the factory stops the host, `RunAsync` wakes up on application stopping, stops the host again and disposes it. A hosted service can therefore be stopped after it has been disposed. `AppMessageRouterService` cancelled a disposed token in `StopAsync`, and `BackgroundTaskService` had the same pattern in its drain timeout and in `WaitForCompletionAsync`. Both services now keep their token sources, and `BackgroundTaskService` keeps its semaphore, for their whole lifetime, which is what `BackgroundService` does with its own stopping token. None of these objects holds a timer, link or wait handle, so nothing is left unreleased (`AppMessageRouterService.cs:25`, `BackgroundTaskService.cs:32`). In production a shutdown signal goes through `RunAsync` alone, which stops once and then disposes, so the sequence there is unchanged.

| Lens | Finding | Severity | Resolution |
|---|---|---|---|
| Code quality | Clean. No lock or flag. The router's `Dispose` now cancels instead of disposing, and `BackgroundTaskService` drops its `Dispose` override. Removing an override is binary compatible. | none | |
| Performance | Clean. Nothing new on the message path. | none | |
| Security | Clean. No change to who can send, read or route a message. | none | |
| Tests | Clean. Four ordered regression tests failed before the fix with `ObjectDisposedException` and pass after it (`AppMessageRouterServiceTests.cs:141` and `:150`, and the last two cases in `BackgroundTaskServiceShutdownTests.cs`). The two integration classes that failed now pass. | none | |
| Temporal determinism | Clean. No workflow or activity code changed. | none | |

One behaviour change: when the router is disposed without being stopped, for example after a failed startup, in-flight Slack and Teams sends are now cancelled. Before, they ran on with a token that could never cancel.

**Log check:** no secrets, tokens, tenant data or personal data in `docs/work-item-log/179/`.
**Scope check:** the new diff is `AppMessageRouterService`, `BackgroundTaskService` and their unit tests. It is outside the share plan and is recorded in the Summary.

## Hand-off
<!-- Signing this gate is the developer's consent to exactly this. The agent stages these files, commits with this
     message, pushes the branch and opens or updates the PR with this title and body. Each file in backticks, one
     per bullet; a folder ends with "/"; a bullet starting "Excluded" lists what stays out. -->
**Commit message:** `feat: share an activation as a link, with share-secret admission and opt-in deny #179`

**Files:**
- `XiansAi.Server.Src/Features/AdminApi/Auth/AdminOnBehalfOfBinder.cs`
- `XiansAi.Server.Src/Features/AdminApi/Auth/CapabilityActions.cs`
- `XiansAi.Server.Src/Features/AdminApi/Auth/ShareSecretAdmissionFilter.cs`
- `XiansAi.Server.Src/Features/AdminApi/Auth/ShareVisitorDenyFilter.cs`
- `XiansAi.Server.Src/Features/AdminApi/Configuration/AdminApiConfiguration.cs`
- `XiansAi.Server.Src/Features/AdminApi/Endpoints/AdminActivationShareEndpoints.cs`
- `XiansAi.Server.Src/Features/AdminApi/Endpoints/AdminAgentAccessEndpoints.cs`
- `XiansAi.Server.Src/Features/AdminApi/Endpoints/AdminAgentActivationEndpoints.cs`
- `XiansAi.Server.Src/Features/AdminApi/Endpoints/AdminAgentDeploymentEndpoints.cs`
- `XiansAi.Server.Src/Features/AdminApi/Endpoints/AdminHealthCheckEndpoints.cs`
- `XiansAi.Server.Src/Features/AdminApi/Endpoints/AdminKnowledgeEndpoints.cs`
- `XiansAi.Server.Src/Features/AdminApi/Endpoints/AdminMessagingEndpoints.cs`
- `XiansAi.Server.Src/Features/AdminApi/Endpoints/AdminOwnershipEndpoints.cs`
- `XiansAi.Server.Src/Features/AdminApi/Endpoints/AdminScheduleEndpoints.cs`
- `XiansAi.Server.Src/Features/AppsApi/Services/AppMessageRouterService.cs`
- `XiansAi.Server.Src/Features/AdminApi/README.md`
- `XiansAi.Server.Src/Shared/Configuration/SharedConfiguration.cs`
- `XiansAi.Server.Src/Shared/Data/Models/ActivationShare.cs`
- `XiansAi.Server.Src/Shared/Data/Models/AgentActivation.cs`
- `XiansAi.Server.Src/Shared/Data/Models/DomainEventTypes.cs`
- `XiansAi.Server.Src/Shared/Repositories/ActivationRepository.cs`
- `XiansAi.Server.Src/Shared/Services/ActivationShareService.cs`
- `XiansAi.Server.Src/Shared/Services/BackgroundTaskService.cs`
- `XiansAi.Server.Src/docs/admin-api/roles.md`
- `XiansAi.Server.Src/mongodb-indexes.yaml`
- `XiansAi.Server.Tests/IntegrationTests/AdminApi/AdminActivationShareEndpointsTests.cs`
- `XiansAi.Server.Tests/TestUtils/XiansAiWebApplicationFactory.cs`
- `XiansAi.Server.Tests/UnitTests/Features/AdminApi/Auth/ShareFiltersTests.cs`
- `XiansAi.Server.Tests/UnitTests/Features/AppsApi/AppMessageRouterServiceTests.cs`
- `XiansAi.Server.Tests/UnitTests/Shared/Services/ActivationShareServiceTests.cs`
- `XiansAi.Server.Tests/UnitTests/Shared/Services/BackgroundTaskServiceShutdownTests.cs`
- `docs/design/179-activation-share.md`
- `docs/work-item-log/179/`

**PR title:** `feat: share an activation as a link #179`

**PR body:**
This adds the platform side of share links for #179, which Agent Studio uses in XiansAiPlatform/agent-studio#179.

An activation can now carry a share: an audience (signed-in users with the link, users from listed email domains, or people who already have access), the domains, an on or off switch, and a secret. The secret is stored only as a SHA-256 hash, which a sparse, non-unique index looks up, and as ciphertext so the owner can copy the link again. New Admin API routes let a caller read, save and reset a share, and resolve a secret for a signed-in visitor. The resolve answer carries only the tenant, agent and activation names and whether the activation is active.

Two endpoint filters keep a share visitor inside the conversation. `ShareSecretAdmissionFilter` runs on the messaging group only when a request carries `X-Share-Secret`. It then admits only the share-visit routes (listen, send, send file, topics, history, delete by topic, and the file download), and only when the participant is the `X-On-Behalf-Of` user, the share is on, the visitor is in the audience and the activation is active. `ShareVisitorDenyFilter` runs on the management groups only when the caller sends `X-Enforce-On-Behalf-Of: true`, and denies users with no role in the tenant. It never grants anything. Clients that send neither header see no change.

Tested with new unit and integration tests and the full non-Temporal suite (2,133 passed). A later full run failed two tests while the host was shutting down. The test factory and `Program.Main`'s `RunAsync` both stop the host, so a hosted service can be stopped after it has been disposed. `AppMessageRouterService` and `BackgroundTaskService` no longer dispose their token sources or semaphore, so a late stop is safe. Production shutdown is unchanged. Please look first at the two filters in `Features/AdminApi/Auth/` and at `ActivationShareService.cs`.

## Developer notes
<!-- The developer writes here. The agent reads it when the file changes, answers in the file, and requests
     the gate again. -->
