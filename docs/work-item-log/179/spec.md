# Spec for #179 Share an agent as a sharable URL

**Type:** feat · **Profile:** full · **Issue:** XiansAiPlatform/agent-studio#179 · **Captured:** 2026-11-27

## Summary

The platform stores a share on one activation and decides who may look it up, chat with it, or change it. The agreed spec is in agent-studio at `docs/work-item-log/179/spec.md` on branch `feat/179-share-agent-url`. This repository implements the server criteria below, with the same numbers.

## From the issue, verbatim

we should be able to share an agent as a URL. sharing can be done anyone with the link, anyone in an email domain, or already has access for (tenant participants above)

## In the developer's words

"proceed. we also need to spec the server changes needed"

"on server specs we need to know what API calls and what tables are involved in the change"

## Questions

None, the product questions are in the agent-studio spec named above.

## Assumptions

| Assumption | Status (confirmed or open) | Developer |
| --- | --- | --- |
| The admin API keeps today's service-credential check. Studio remains the per-user gate for creating or changing a share. The server enforces the audience on secret lookup and on conversation send and read, and it rejects a share write for a different tenant. | open | |

## Acceptance criteria

These are the criteria from the agent-studio spec that this repository must meet.

AC3. Given sharing for an activation is "email domain" and the owner has listed one or more domains, when a signed-in user whose email domain is on the list opens the URL, then they get the same chat-only access as AC2. When the domain is not on the list, then they see a denial and no conversation is loaded.

AC4. Given sharing for an activation is "existing access", when a TenantParticipant or higher role of that tenant, or a user with an explicit Read, Write, or Owner grant on the agent, opens the URL, then they reach that activation's conversation. When anyone else opens it, then they see a denial and receive no new access.

AC5. Given sharing is off for an activation, or the owner has reset that activation's link, when someone opens a URL that was issued for that activation before the change, then the URL is denied. A link for another activation of the same agent still works.

AC7. Given a link visitor or a domain visitor is in the shared conversation, when they call an edit, settings, knowledge, schedule, or access-management action for that activation or its agent, then the action is rejected.

AC8. Given an owner saves the audience, the domains, or a new link secret for an activation, when another session loads the same activation, then it sees the saved setting. The record is stored for that activation in that tenant on the platform. Studio does not keep a second copy.

AC9. Given a signed-in user presents a secret, when the secret matches one live share and the user matches that share's audience, then the platform returns that activation's tenant id, agent name, activation name, and whether the activation is active, and no other data from the tenant. Studio keeps the tenant id on its server and does not send it to the browser. When the secret is unknown, sharing is off, the secret has been replaced, or the user does not match the audience, then the platform returns a denial and no activation content.

AC10. Given a signed-in user matches the audience of a live share and the activation is active, when they send or read messages for that activation through the share URL, or delete one of their own topics there, then the platform accepts the request. A visitor can delete only their own topics. The platform does not add the user to the tenant and does not add a Read, Write, or Owner grant. A messaging request made through the share URL carries the share secret. A request without it keeps today's behaviour.

AC11. Given a signed-in user does not match the audience, or the activation is not active, when they send, read, or delete messages through the share URL, then the platform denies the request, does not create a conversation, and deletes nothing.

AC12. Given a user is admitted only by "signed-in users with the link" or by an email domain, when they request an agent edit, an activation edit, knowledge, a schedule, or an access-list change, then the platform rejects the request.

AC13. Given a share is written for an activation, when the activation belongs to another tenant, then the platform rejects the write. A share write is accepted only on the admin surface for that activation's tenant, after Studio has allowed the caller, as it does for the access lists (`src/app/api/agent-deployments/[agentId]/access/_guard.ts:16`).

**Out of scope**

- AC1, AC2, and AC6, which are Studio.
- A change to Xians.Lib.
- Use of the URL with no sign-in.
- Sending the URL by email, or inviting a specific address.
- More than one live link per activation.
- One URL that covers every activation of an agent.
- Granting Write or Owner through the URL.
- Adding the visitor to the tenant directory.
- Sharing an activation into another tenant, or publishing the agent as a template.
- Replacing the existing named-user Read, Write, and Owner editor.

## API calls and collections

The platform stores these records in MongoDB collections. The admin surface is `/api/v1/admin` (`XiansAi.Server.Src/Features/AdminApi/Constants/AdminApiConstants.cs:16`). Studio calls it with the service credential and passes the signed-in user's identity on the share and conversation calls. The secret is sent in the request body, not in the path.

| Call | Covers | What changes |
| --- | --- | --- |
| `GET /api/v1/admin/tenants/{tenantId}/agentActivations/{activationId}/share` | AC8 | New. Returns the audience, the domains, whether sharing is on, and the current secret. |
| `PUT /api/v1/admin/tenants/{tenantId}/agentActivations/{activationId}/share` | AC8, AC13 | New. Saves the audience, the domains, and on or off. A write for an activation in another tenant is rejected. |
| `POST /api/v1/admin/tenants/{tenantId}/agentActivations/{activationId}/share/reset` | AC5 | New. Replaces the secret. The previous secret stops resolving. Another activation is left as it is. |
| `POST /api/v1/admin/shares/resolve` | AC3, AC4, AC9 | New. The body carries the secret and the signed-in user. A match returns that activation's tenant id, agent name, activation name, and whether it is active. Any other case returns a denial, no tenant id, and no other tenant data. |
| `POST /api/v1/admin/tenants/{tenantId}/messaging/send` and `POST .../messaging/send/file` | AC3, AC4, AC10, AC11 | Existing (`XiansAi.Server.Src/Features/AdminApi/Endpoints/AdminMessagingEndpoints.cs:440` and `:506`). Gains an optional `X-Share-Secret` header. With it, a request is accepted only when the user matches a live share and the activation is active, and a denial creates no conversation. Without it, nothing changes. |
| `GET .../messaging/history`, `/topics`, `/unread`, `/listen`, and `/files/{fileId}` | AC10, AC11 | Existing (`AdminMessagingEndpoints.cs:361`). The same optional header and the same check as send. A denied `/listen` creates no thread, and a share visitor can download only their own files. |
| `DELETE /api/v1/admin/tenants/{tenantId}/messaging/messages` | AC10, AC11 | Existing (`AdminMessagingEndpoints.cs:757`), keyed by agent, activation, participant, and topic. Gains the same optional `X-Share-Secret` header and the same check as send. With it, a matching visitor deletes only their own messages for that activation and topic, and a denial deletes nothing. Without it, nothing changes. |
| Knowledge under `.../knowledge`, schedules under `.../agents/{agentName}/schedules`, activation update, activate, deactivate, and delete, agent deployment writes under `.../agentDeployments`, and agent access writes under `.../agents/{agentId}/access` | AC7, AC12 | Existing. When Studio opts in with `X-Enforce-On-Behalf-Of: true`, a request is rejected when the `X-On-Behalf-Of` user has no role in the tenant and is not a SysAdmin. The header can deny but never grant, and a request without the opt-in header is unchanged. |

| Collection | Where | Role |
| --- | --- | --- |
| `activations` | `XiansAi.Server.Src/Shared/Repositories/ActivationRepository.cs:37` | Written. The share sits on the activation document: audience, domains, on or off, and one current secret. |
| `agents` | `XiansAi.Server.Src/Shared/Repositories/AgentRepository.cs:75` | Read. Existing access checks `read_access`, `write_access`, and `owner_access` (`XiansAi.Server.Src/Shared/Data/Models/Agent.cs:41`). Those lists are not changed. |
| `users` | `XiansAi.Server.Src/Shared/Repositories/UserRepository.cs:81` | Read. The domain check uses the email. Existing access uses the tenant roles. The user is not given a tenant role. |
| `conversation_thread` | `XiansAi.Server.Src/Shared/Repositories/ConversationRepository.cs:399` | Written only when an admitted user sends a message, on the existing send path. A denial does not create a thread. |
| `conversation_message` | `XiansAi.Server.Src/Shared/Repositories/ConversationRepository.cs:398` | Written and read with the thread, on the existing messaging path. A denial returns none. |

## Definition of done

- [ ] Every acceptance criterion is covered by a test
- [ ] Docs updated where behaviour, setup or a public contract changed
- [ ] Review rounds in ship.md resolved
- [ ] PR opened and linked to the issue

## Change requests

### CR1, 2026-11-27, raised at plan

**Developer's words:** "Only when the request carries the share secret; other callers stay unchanged" and "Let X-On-Behalf-Of deny a share-only visitor on those routes, never grant"

**Deviates from:** AC10 and AC11, which applied the share rule to every messaging request. AC7 and AC12 keep their wording. This entry records how the platform tells who the visitor is. It mirrors CR1 in the agent-studio spec.

**Wanted:**

1. AC10 and AC11 apply to messaging requests made through the share URL. Those requests carry the share secret.
2. A messaging request without the share secret keeps today's behaviour for every caller.
3. For AC7 and AC12, the platform identifies the visitor from the identity Studio sends on behalf of the signed-in user. That identity can deny a user who has no role in the tenant, and it never grants access.

### CR3, 2026-11-28, raised at plan

**Developer's words:** "Resolve also returns the tenant id, kept on Studio's server and never sent to the browser"

**Deviates from:** AC9, which listed only the agent name, the activation name, and whether the activation is active. Every messaging route carries the tenant in its path, so Studio cannot make a share visitor's messaging calls without it. It mirrors CR3 in the agent-studio spec. CR2 there added Studio criteria only.

**Wanted:**

1. A successful resolve also returns the activation's tenant id.
2. Studio uses it only on its server, to call the platform for that share visit. It is not sent to the browser and is not taken from the browser.
3. A denial still returns no tenant id and no other tenant data.

### CR4, 2026-11-28, raised at plan

**Developer's words:** "we need to let visitors delete their threads"

**Deviates from:** AC10 and AC11, which covered only sending and reading through the share URL. It mirrors CR4 in the agent-studio spec.

**Wanted:**

1. A visitor admitted by a live share can delete one of their own topics on the share page.
2. The platform checks the share secret on the delete-messages route in the same way as on send. It deletes only the visitor's own messages for that activation and topic.
3. A visitor who does not match, an inactive activation, or a secret for another activation is denied, and nothing is deleted.
4. A delete request without the share secret keeps today's behaviour.

## Developer notes

This file is the server slice. Confirm or correct the open assumption above. The product decisions stay in the agent-studio spec.

Answered on 2026-11-27. You wrote: "on server specs we need to know what API calls and what tables are involved in the change". The calls and the MongoDB collections are under "API calls and collections". The share is stored on the existing `activations` document. Correct a path or a collection in that section if it should be different.

Updated on 2026-11-28. CR3 adds the tenant id to a successful resolve, in AC9 and in the resolve row. The deny row under "API calls and collections" now names the `X-Enforce-On-Behalf-Of: true` opt-in from the signed plan. That keeps clients that do not opt in unchanged, as CR1 says.

Updated on 2026-11-28 for CR4. AC10 and AC11 now cover deleting one's own topic through the share URL, and "API calls and collections" has a row for `DELETE .../messaging/messages`.
