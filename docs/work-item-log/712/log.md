# Log for #712 Clear compiler warnings from the server build

Short entries, newest last, written with `xians-dlc log --title "..."`. What was done, decided and verified, so
the next session can continue without re-reading everything. Clarifications that leave the acceptance criteria
unchanged go here too.

## 2026-12-03 04:48 Cleared the four compiler warnings

Published spec v1 to the issue. Added the Export and Erasure parameter tags on CollectionRules, and null-forgave the two GetString calls in the webhook assertions. The server and test build succeeded with 0 warnings when CS1573 and CS8631 are errors. The webhook integration test was left to the suite already running in the developer's terminal.
