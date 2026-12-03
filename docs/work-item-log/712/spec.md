<!-- Committed to the repo and kept for audit. Never paste secrets, tenant data or personal data (names, emails,
     phone numbers); describe them instead. Guidance sits in comments like this one; the agent writes under the
     headings and leaves no {{placeholder}} behind. Follow the "Writing" rule in AGENTS.md: plain, relaxed
     sentences, readable by someone who has not opened the code.
     Light profile: this one file carries the spec and the plan, and signing it unlocks code. -->
# Spec for #712 Clear compiler warnings from the server build

**Type:** chore · **Profile:** light · **Issue:** XiansAiPlatform/XiansAi.Server#712 · **Captured:** 2026-12-03

## Summary

A `dotnet test` build of the server succeeds and prints four compiler warnings. Two are missing XML parameter tags on the privacy collection rules, and two are nullable `string` values passed to `Assert.Equal` in the admin webhook-target test. This change clears those warnings and leaves export, erasure, and health-check behaviour as they are.

## From the issue, verbatim

## Summary

`dotnet test` in `XiansAi.Server.Tests` builds successfully and reports four compiler warnings. They are documentation and nullability mismatches. They do not change runtime behaviour.

## Warnings

1. CS1573 in `XiansAi.Server.Src/Shared/Services/Privacy/MongoPersonalDataContributors.cs`, on the `CollectionRules` constructor. The XML comment documents the optional fields and leaves out `Export` and `Erasure`.
2. CS8631 twice in `XiansAi.Server.Tests/IntegrationTests/AdminApi/AdminApiTemporalHealthCheckSchedulerTests.cs`, on the `Assert.Equal` calls that compare webhook method names and webhook names. `JsonElement.GetString()` is `string?`, so the assertion binds `T` to `string?`, which does not satisfy `IEquatable<string?>`.

## Wanted

Clear these four warnings. Export, erasure, and health-check behaviour stay the same. A build of the server and its tests should no longer report CS1573 from `CollectionRules` or CS8631 from those two assertions.

Work-item type: chore.

## In the developer's words

"can we fix these warnings? create an issue of type chore and proceed with it."

## Questions

None, the build output already names the four warnings and the two files.

## Assumptions

| Assumption | Status (confirmed or open) | Developer |
|---|---|---|
| This is one task on one branch in XiansAi.Server. | confirmed by the request for a single issue | |
| The GitHub issue type is Task, because the organisation only offers Task, Bug, and Feature. The work-item type is chore. | open | |
| Only the four warnings from that build are in scope. | confirmed by the attached build output | |
| A null-forgiving `GetString()` is enough for the test warnings. The same method already uses it for the workflow type name, and the operator does not change the value at run time. | confirmed by reading the test | |

## Acceptance criteria

AC1. Given the `CollectionRules` record, when the server project is built, then the compiler does not report CS1573 for the `Export` or `Erasure` parameters.

AC2. Given the webhook-target assertions in the admin health-check test, when the test project is built, then the compiler does not report CS8631 on those two `Assert.Equal` calls.

AC3. Given those same assertions, when they compare webhook method names and webhook names, then they still expect `github-push` and `health-ping` as the methods and `github-push` as the webhook.

**Out of scope**

- Any compiler warning that was not in that build output.
- Turning warnings into errors for the solution.
- Changing export shapes, erasure actions, or the health-check response.

## Docs consulted

- `docs/glossary.md` in the home repository. It names the Admin API and the tenant. It has no term for compiler warnings or personal-data export.
- `docs/coding-standards.md` in the home repository, for the .NET and test rules.
- `XiansAi.Server` has no `AGENTS.md` or `README.md` at the repository root. The privacy rules live in `MongoPersonalDataContributors.cs` and the failing assertions live in `AdminApiTemporalHealthCheckSchedulerTests.cs`.

## Gap analysis

The build is clean apart from four warnings.

CS1573 is at `XiansAi.Server.Src/Shared/Services/Privacy/MongoPersonalDataContributors.cs:57`. `CollectionRules` is a record with a primary constructor. Its XML comment has `<param>` tags for `SecretFields`, `PersonFields`, `PersonArrayFields`, and `OwnOrUnattributedFields`. It has none for `Export` (line 58) or `Erasure` (line 59). The compiler warns once for each missing tag. The record is internal, and the tags are documentation only.

CS8631 is at `XiansAi.Server.Tests/IntegrationTests/AdminApi/AdminApiTemporalHealthCheckSchedulerTests.cs:180` and `:184`. Each `Assert.Equal` passes a collection of string literals and an array from `JsonElement.GetString()`. `GetString()` returns `string?`, so the compiler picks `Assert.Equal<T>(ReadOnlySpan<T>, T[])` with `T` as `string?`. That type does not satisfy `IEquatable<string?>`. Line 176 of the same method already writes `GetString()!` when it reads the workflow type, and that call does not warn.

The gap is the two missing parameter tags and the two `GetString()` calls that are still typed as `string?`. No behaviour depends on either warning.

**Confidence:** high, **Assumed:** None, **Not verified:** a fresh build after the edit, which waits until this spec is signed.

## Impact

| Affected | Effect | Severity | Mitigation | Traced by |
|---|---|---|---|---|
| Server and test build output | The four warnings disappear. Runtime behaviour stays the same. | low | The XML tags add no code, and the null-forgiving operator does not change the compared values. | `MongoPersonalDataContributors.cs:57`, `AdminApiTemporalHealthCheckSchedulerTests.cs:176` |

## Change plan

| Category | Files | Change | Breaking | Risk | Rollback |
|---|---|---|---|---|---|
| Data model | None | Not applicable, no stored shape changes. | No | None | None |
| Public contracts | `XiansAi.Server.Src/Shared/Services/Privacy/MongoPersonalDataContributors.cs` | Add `<param>` tags for `Export` and `Erasure` on `CollectionRules`. The type stays internal. | No | A reader could mistake a comment for a behaviour change. The tags only describe the existing parameters. | Revert the comment. |
| Temporal workflows | None | Not applicable, no workflow code changes. | No | None | None |
| Config and secrets | None | Not applicable, no configuration changes. | No | None | None |
| Security and tenancy | None | Not applicable, export and erasure rules stay as they are. | No | None | None |
| Tests | `XiansAi.Server.Tests/IntegrationTests/AdminApi/AdminApiTemporalHealthCheckSchedulerTests.cs` | Null-forgive the two `GetString()` calls inside the webhook method and webhook name assertions, matching line 176. The expected names stay `github-push`, `health-ping`, and `github-push`. | No | If a name were null, the assertion would still fail the same way, because the operator does not change the value. | Revert the two operators. |
| Docs | `docs/work-item-log/712/` | The work-item log only. No public documentation changes. | No | None | Revert the log. |

## Diagrams

Not applicable, the change adds documentation tags and a null-forgiving operator. No flow, model, or lifecycle changes.

## Test cases

| Case | Covers | Type | Steps | Expected |
|---|---|---|---|---|
| Build the server project | AC1 | manual | `dotnet build XiansAi.Server.Src/XiansAi.Server.csproj` and read the warning list. | No CS1573 for `CollectionRules`. |
| Build the test project | AC2 | manual | `dotnet build XiansAi.Server.Tests/XiansAi.Server.Tests.csproj` and read the warning list. | No CS8631 at the two webhook assertions. |
| Existing webhook-target assertion | AC3 | integration | Read the two `Assert.Equal` calls after the edit. Run the existing test only if the local stack is already up. | Expected names are still `github-push` and `health-ping` for methods, and `github-push` for the webhook. |

## Definition of done

- [ ] Every acceptance criterion is covered by a test
- [ ] Docs updated where behaviour, setup or a public contract changed
- [ ] Review rounds in ship.md resolved
- [ ] PR opened and linked to the issue

## Change requests

None yet.

## Developer notes
