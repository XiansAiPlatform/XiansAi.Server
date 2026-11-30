# Log for #179 Share an agent as a sharable URL

Short entries, newest last, written with `xians-dlc log --title "..."`. What was done, decided and verified, so
the next session can continue without re-reading everything. Clarifications that leave the acceptance criteria
unchanged go here too.

## 2026-11-27 12:02 Secret index decision for the plan

The developer chose a sparse, non-unique index on share.secret_hash in activations instead of a unique one. 256-bit secrets make uniqueness unnecessary, and building a unique index on an existing collection can fail on some MongoDB-compatible hosts, leaving the lookup unindexed. Every other new query is covered by existing indexes: activations tenant_id, name, agent_name; users user_id_1 and email_1; agents name_1_tenant_1; conversation_thread thread_lookup. Apply this to plan.md (Data model row, a performance row in Impact) once the server spec is signed, then request the plan.

## 2026-11-28 13:28 Review round 1 answered

Implementation is complete in the server and the first review round is answered in ship.md. With X-Share-Secret, the admission filter now admits only the share-visit routes by endpoint name, so mark-read and delete-all-for-an-activation are denied. The opt-in deny filter now also covers ownership and health checks. A file download needs an active activation, resolve must match X-On-Behalf-Of, the domain count is checked before parsing, and a turned-off share drops out of the sparse index. Integration tests now cover every filtered management group with and without the opt-in, plus own-topic delete, a secret used on another activation, and denied send and listen creating no thread. The full non-Temporal suite passes with 2,133 tests.

## 2026-11-29 15:20 Router shutdown no longer fails teardown

StopAsync and Dispose on AppMessageRouterService now share a gate, so Cancel is not called after the routing token is disposed. The new unit tests failed with ObjectDisposedException before the fix, and 16 passed after it.

## 2026-11-29 15:35 Shutdown fix simplified and extended

Root cause: under WebApplicationFactory, Program.Main still runs RunAsync, so the factory and RunAsync both stop the host and a hosted service can be stopped after dispose. AppMessageRouterService and BackgroundTaskService no longer dispose their token sources or semaphore. Four ordered regression tests failed before and pass after; KnowledgeEndpointsTests and AdminActivationShareEndpointsTests pass (58).

## 2026-11-30 04:22 PR review round 1 answered

The developer asked: "check the review comments posted on github for both prs and fix what is appropriate to fix". All ten open threads on XiansAi.Server#702 are in `pr-review.md` with a proposed decision.

Six are fixed: the test request is disposed, a test field is readonly, the file download branch uses an explicit `if`, a comment says why the admission filter lowercases the visitor, the existing-access tests cover the read, write and owner lists, and the deny filter's summary now names every Admin API group left without it and why (W1, option b). Four wait for the developer, including the decrypt catch below: S1 (make `X-On-Behalf-Of` mandatory on resolve) would change the resolve contract, so it is proposed as a decline or a change request; S4 is already the case; S6 is deferred.

Narrowing the generic decrypt catch was tried and failed `Get_WhenSecretCannotBeDecrypted_ReturnsViewWithoutSecret`, because any decrypt failure must leave the owner able to reset the share. The catch stays broad, with a clearer comment, and that thread is proposed as a decline. The 86 share tests pass.

## 2026-11-30 08:28 Review round 1 shipped

The ship sign-off covered the review round 1 fixes. They are committed as ffae8d40, pushed, and XiansAi.Server#702 is updated. All ten review threads are replied to with the reasons recorded in pr-review.md and resolved.
