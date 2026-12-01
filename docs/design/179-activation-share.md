# Design: Share an activation as a URL (#179)

**Item:** [XiansAiPlatform/agent-studio#179 Share an agent as a sharable URL](https://github.com/XiansAiPlatform/agent-studio/issues/179). The server slice is specified in `docs/work-item-log/179/spec.md`.

## Summary

An owner can turn on sharing for one agent activation and pick who may use the link: any signed-in user, signed-in users from listed email domains, or users who already have access to the tenant or the agent. Agent Studio turns the link into a chat-only page. The server stores the share on the activation, resolves a secret to the activation, and admits or denies each messaging call made through the link. A visitor is never added to the tenant and never gets a Read, Write, or Owner grant.

## Data

The share lives on the existing `activations` document under `share` (`Shared/Data/Models/ActivationShare.cs`). It holds the audience, the domains, whether it is on, the SHA-256 hash of the secret, the secret encrypted with `EncryptionKeys:UniqueSecrets:ActivationShareSecretKey` (falling back to the base secret), and who changed it and when. The hash is what lookups use, through the sparse, non-unique index `share_secret_hash_1` in `mongodb-indexes.yaml`. Turning sharing off clears the secret, and turning it on or resetting issues a new 32-byte one, so an old link stops working.

Admission also reads `users` (roles and lockout), `agents` (owner, write and read lists, for the existing-access audience), `conversation_messages` (through the existing messaging handlers), and the message file store for downloads.

## Routes

| Route | Capability | What it does |
|-------|-----------|--------------|
| `GET .../tenants/{tenantId}/agentActivations/{activationId}/share` | `tenant.activationShare.access` | Returns the share and the current secret. |
| `PUT .../agentActivations/{activationId}/share` | `tenant.activationShare.access` | Saves audience, domains, and on or off. |
| `POST .../agentActivations/{activationId}/share/reset` | `tenant.activationShare.access` | Issues a new secret. |
| `POST /api/v1/admin/shares/resolve` | `shares.resolve` | Takes the secret and the visitor and returns tenant id, agent name, activation name, and whether the activation is active, or a denial with none of them. A TenantAdmin key resolves only shares in its own tenant. |

Saves and resets emit `activation.share.changed` without the secret (`Shared/Events/DomainEventTypes.cs`).

## Headers

`X-Share-Secret` on any messaging route makes `ShareSecretAdmissionFilter` (`Features/AdminApi/Auth/ShareSecretAdmissionFilter.cs`) check the secret, the named activation, that it is active, that `participantId` is the `X-On-Behalf-Of` identity, and that the identity matches the audience. A file download also needs the file to belong to that identity. The filter sits on the whole messaging group, so any messaging route called with the header is checked the same way. It runs before the handler, so a denied `/listen` creates no thread and a denied delete removes nothing.

`X-Enforce-On-Behalf-Of: true` makes `ShareVisitorDenyFilter` (`Features/AdminApi/Auth/ShareVisitorDenyFilter.cs`) deny the knowledge, schedule, activation, deployment, agent access, and share groups to a user who is neither a SysAdmin nor holds an approved role in the route tenant. Studio sends it for its signed-in users. It can deny but never grant, and clients that do not send it see no change. `docs/admin-api/roles.md` documents both headers.
