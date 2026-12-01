# Ship for #704 Document DB string metadata filters match nothing

**Profile:** light · **Spec:** spec.md · **Written:** 2026-11-30

## Summary

`BuildFilter` now passes each metadata value to the MongoDB driver as a `BsonValue`, so a string tag matches the stored document. A new Lib agent cycle saves a user memory and a shared memory and reads each one back by `agentMemoryScope`. The same test returned no keys before the filter change and the expected reply after it.

## Verification

| Check | Command | Result |
|---|---|---|
| Regression before the fix | `dotnet test XiansAi.Server.Tests/XiansAi.Server.Tests.csproj --filter "FullyQualifiedName~DocumentDbMetadataAgent_QueryByStringMetadata_ReturnsMatchingScope"` | Failed. Reply was `run:2:user::shared::other:0`. Both documents were saved. Both metadata queries were empty. |
| Regression after the fix | same command | Passed. 1 test, 22 seconds. Reply `run:2:user:user-memory:shared:shared-memory:other:0`. |
| Build | the same `dotnet test` compile | Succeeded. Two existing `CS8631` warnings in `AdminApiTemporalHealthCheckSchedulerTests.cs`, unchanged by this item. |

Diff shown to the developer on: 2026-11-30

## Review rounds

### Round 1, 2026-11-30
**Verdict:** pass

| Lens | Finding | Severity | Resolution |
|---|---|---|---|
| Code quality | Clean. Both branches of the metadata value assign a `BsonValue`, which is what stops the driver writing a type wrapper. The new cycle follows the existing Lib agent host. | none | none |
| Performance | Clean. The filter is the same equality clause. No new query, loop, or index. | none | none |
| Security and tenancy | Clean. Tenant, agent, activation, and participant clauses are unchanged and still combined with the metadata clause. No new endpoint and no personal data in the log. | none | none |
| Tests | Clean. The regression was seen failing (`run:2:user::shared::other:0`) before the filter change and passing after it. It covers AC1, AC2, and the agent path of AC3. | none | none |
| Temporal determinism | Clean. The chat handler is an activity, the same shape as the other Document DB cycles. No workflow command order changed. | none | none |

**Log check:** no secrets or personal data in the log folder.
**Scope check:** the diff matches the plan. `BuildFilter`, the new cycle, and the four integration-test catalog pages.

## Hand-off

**Commit message:** `fix: match string document metadata filters #704`

**Files:**
- `XiansAi.Server.Src/Features/AgentApi/Repositories/DocumentRepository.cs`
- `XiansAi.Server.Tests/IntegrationTests/AdminApi/AdminApiTemporalDocumentDbMetadataAgentLifecycleTests.cs`
- `XiansAi.Server.Src/docs/integration-tests/index.md`
- `XiansAi.Server.Src/docs/integration-tests/lib-agent-workflows.md`
- `XiansAi.Server.Src/docs/integration-tests/suites.md`
- `XiansAi.Server.Src/docs/integration-tests/temporal.md`
- `docs/work-item-log/704/`

**PR title:** `fix: match string document metadata filters #704`

**PR body:**
Document DB queries that filter on a string metadata tag, such as `agentMemoryScope`, now match the stored document. `BuildFilter` passes the value as a `BsonValue`. Passing it as `object` made the driver write a type wrapper, so every string filter matched nothing. A Lib agent cycle saves a user memory and a shared memory and reads each scope back.

Tested with `dotnet test --filter "FullyQualifiedName~DocumentDbMetadataAgent_QueryByStringMetadata_ReturnsMatchingScope"`. It failed before the filter change (`run:2:user::shared::other:0`) and passed after it.

## Developer notes
