# Spec for #704 Document DB string metadata filters match nothing

**Type:** fix · **Profile:** light · **Issue:** XiansAiPlatform/XiansAi.Server#704 · **Captured:** 2026-11-30

## Summary

A Document DB query that filters on a string metadata tag matches nothing, even when the document was saved with that tag. This change makes `BuildFilter` pass the tag value as a `BsonValue`, and adds a Lib agent integration test that saves two scoped memories and reads each one back by `agentMemoryScope`.

## From the issue, verbatim

### Summary

A string metadata filter on Document DB queries matches no documents. Records are stored correctly. Reading them back with `MetadataFilters` is what fails.

Agents that keep "user" and "shared" memories apart by filtering on a metadata tag such as `agentMemoryScope` get an empty result for every read. An unfiltered query for the same type still returns the records.

### Cause

In `DocumentRepository.BuildFilter`, the metadata value is passed to the MongoDB driver as `object`:

```csharp
var filterValue = kvp.Value is JsonElement jsonElement
    ? ConvertJsonElementToBsonValue(jsonElement)
    : kvp.Value;

filter &= builder.Eq($"metadata.{kvp.Key}", filterValue);
```

The ternary result is typed as `object`, so `builder.Eq` serializes a type wrapper instead of the string:

```json
{ "metadata.agentMemoryScope": { "_t": "MongoDB.Bson.BsonString, MongoDB.Bson", "_v": "user" } }
```

Every string metadata filter therefore matches nothing.

### How it was confirmed

- A stored record was found by every query until the metadata filter was added, which returned 0.
- In MongoDB the records are stored correctly: activation, participant, and metadata are present.
- Building the server filter in isolation produced the wrapped value above.

The existing Lib Document DB integration tests pass because they never filter on metadata.

### Fix

Pass the value as a `BsonValue` so the driver writes the plain value. In `DocumentRepository.BuildFilter`, declare `filterValue` as `BsonValue` and use `BsonValue.Create(kvp.Value)` when the value is not a `JsonElement`.

### Test

Add a Lib-backed integration test, on the same dynamically registered agent host as the other Document DB cycles, that:

1. Saves two `memory` documents tagged `agentMemoryScope` = `user` and `shared`.
2. Queries by type only and finds both.
3. Queries with `MetadataFilters` for `user` and gets only the user document.
4. Queries for `shared` and gets only the shared document.
5. Queries for a tag that was not saved and gets nothing.

Expected agent reply: `run:2:user:user-memory:shared:shared-memory:other:0`.

Today the unfiltered query returns 2 and both tagged queries return no keys.

## In the developer's words

"can we create an agent lib backed integration test where an agent saves its memories into xians document db apis and then read them to see if they are accessible. see if there are tests available for this already in the integration tests where we have an agent dynamically registered for running the tests"

"write an integration test to prove that the issue exists with meta data fiters"

"lets work on this"

## Questions

None, the issue already names the filter change and the regression test.

## Assumptions

| Assumption | Status (confirmed or open) | Developer |
|---|---|---|
| This is one task in XiansAi.Server. The agent library and the agent's own client-side scope check stay as they are. | open | |
| Documents already stored with a plain string tag need no migration. The bug is only in the query filter. | confirmed by the issue | |
| The regression test is a new Lib cycle on `LibAgentWorkflowHost`, separate from the existing Document DB, Document DB SDK, and Document context cycles. | open | |
| Number and boolean metadata tags get the same `BsonValue` encoding. The new test covers the string tag that failed in production. | open | |

## Acceptance criteria

AC1. Given a running agent has saved two `memory` documents, one tagged `agentMemoryScope` = `user` and one tagged `shared`, when that agent queries the type with no metadata filter, then both documents are returned.

AC2. Given those two documents, when the agent queries with `MetadataFilters` `agentMemoryScope` = `user`, then only the user document is returned. When the filter is `shared`, then only the shared document is returned. When the filter is a value that was not saved, then no document is returned.

AC3. Given the metadata value arrives as a `JsonElement` or as a plain string, when `BuildFilter` adds the equality, then the value passed to the driver is a `BsonValue` and a string tag matches the stored string. AC2 is the regression that fails while the value is still typed as `object`.

**Out of scope**

- A change to Xians.Lib, or moving an agent back from checking the scope tag on the results to filtering on the server.
- A migration of stored documents.
- A separate test for number, boolean, array, or nested metadata values.
- A separate test for `CountAsync` and `DeleteByFilterAsync`. They call the same `BuildFilter`, so they pick up the encoding, and this item does not add cases for them.

## Docs consulted

- `docs/glossary.md` in the home repository. Document DB is not a glossary term. Knowledge is a different store.
- `XiansAi.Server.Tests/README.md` for how a single Temporal class is run.
- `XiansAi.Server.Src/docs/integration-tests/lib-agent-workflows.md` for the existing Document DB cycles and the rule that new coverage is a separate test on `LibAgentWorkflowHost`.
- `XiansAi.Server.Src/Features/AgentApi/Repositories/DocumentRepository.cs` `BuildFilter`.

## Gap analysis

The issue asks for two things. String metadata filters must match the documents that were saved with that tag, and a Lib agent cycle must prove it by saving `user` and `shared` memories and reading each scope back.

Today `BuildFilter` at `XiansAi.Server.Src/Features/AgentApi/Repositories/DocumentRepository.cs:281` converts a `JsonElement` with `ConvertJsonElementToBsonValue` and otherwise keeps `kvp.Value`. The variable is `object` either way. `builder.Eq` at line 285 then serializes a type wrapper (`_t` / `_v`) instead of the plain string. `QueryAsync` (line 184), `CountAsync` (line 306), and `DeleteByFilterAsync` (line 529) all use that filter. Saves write the tag as a plain string, which is why an unfiltered query still finds the records.

The three existing Lib Document DB cycles query by type, key, id, and scope fields such as participant. None of them set `MetadataFilters`, so they stay green.

The gap is the type of the value handed to `builder.Eq`. Declaring it as `BsonValue`, and using `BsonValue.Create` when the incoming value is not a `JsonElement`, makes the driver write the plain value. The new cycle is the regression: it fails on the current filter and passes after the change.

**Confidence:** high, **Assumed:** the agent HTTP path is what produces the wrapped filter in production, **Not verified:** number and boolean tags against a running server

## Impact

| Affected | Effect | Severity | Mitigation | Traced by |
|---|---|---|---|---|
| Agents that filter documents on a string metadata tag | Queries start returning the saved documents | high | The regression cycle saves both scopes and reads each one back | `DocumentRepository.cs:281` |
| `CountAsync` and `DeleteByFilterAsync` | The same encoding, so a metadata filter starts matching there too | medium | No new cases in this item; both methods call `BuildFilter` | `DocumentRepository.cs:306` and `DocumentRepository.cs:529` |
| Existing Document DB Lib cycles | Unchanged. They do not set `MetadataFilters` | low | Left as separate cycles | `lib-agent-workflows.md` Document DB rows |
| Stored documents | No shape change | low | No migration | Issue confirmation that stored metadata is already a plain string |

## Change plan

| Category | Files | Change | Breaking | Risk | Rollback |
|---|---|---|---|---|---|
| Data model | None | Not applicable, stored documents keep their shape | no | none | none |
| Public contracts | `XiansAi.Server.Src/Features/AgentApi/Repositories/DocumentRepository.cs` | `BuildFilter` passes each metadata value as a `BsonValue`. The query request shape is unchanged. A string tag matches the stored string. | no | A caller that depended on the empty result will start seeing documents | Revert the filter assignment |
| Temporal workflows | None | Not applicable, no workflow command order changes. The new test only hosts an agent the way the other Document DB cycles do | no | none | none |
| Config and secrets | None | Not applicable, no new settings | no | none | none |
| Security and tenancy | `DocumentRepository.cs` `BuildFilter` | Tenant, agent, activation, and participant clauses stay as they are. The metadata clause is still AND-ed with them | no | A wider match is limited to documents that already passed those clauses | Revert the filter assignment |
| Tests | `XiansAi.Server.Tests/IntegrationTests/AdminApi/AdminApiTemporalDocumentDbMetadataAgentLifecycleTests.cs` | New Lib cycle. Chat `run` saves the two memories and replies `run:2:user:user-memory:shared:shared-memory:other:0` | no | Temporal collection runtime, same as the other Lib cycles | Delete the test class |
| Docs | `XiansAi.Server.Src/docs/integration-tests/lib-agent-workflows.md`, `temporal.md`, `suites.md`, `index.md` | Name the new cycle next to the other Document DB cycles, including the filter command | no | Catalog drift if a list is missed | Revert the doc edits |

## Diagrams

Not applicable, the query path is unchanged. Only the BSON value inside the existing metadata equality changes.

## Test cases

| Case | Covers | Type | Steps | Expected |
|---|---|---|---|---|
| `DocumentDbMetadataAgent_QueryByStringMetadata_ReturnsMatchingScope` | AC1, AC2, AC3 | integration | Register a Lib agent, deploy and activate it, chat `run`. The handler saves `user-memory` and `shared-memory` with `agentMemoryScope`, then queries with no filter, with `user`, with `shared`, and with `missing`. | Reply `run:2:user:user-memory:shared:shared-memory:other:0`. On the current server the tagged queries come back with no keys. |

## Definition of done

- [ ] Every acceptance criterion is covered by a test
- [ ] Docs updated where behaviour, setup or a public contract changed
- [ ] Review rounds in ship.md resolved
- [ ] PR opened and linked to the issue

## Change requests

None yet.

## Developer notes
