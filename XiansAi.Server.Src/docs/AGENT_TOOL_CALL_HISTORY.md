# Agent tool-call history

An agent can store the tool calls it makes during a conversation and read them back with the history, so
on the next turn its model still knows which call ran, with which arguments, and what it returned. Users
never see these records. Issue: #639.

## Storing a tool call

`POST /api/agent/conversation/outbound/tool-call` (agent certificate, same as the other `outbound/*`
endpoints)

```json
{
  "workflowId": "tenant-a:Sales Agent:Conversational:default",
  "participantId": "jane@example.com",
  "scope": null,
  "callId": "call_8f2c",
  "toolName": "create_bookings",
  "arguments": { "dates": ["2026-12-01", "2026-12-02"] },
  "result": { "bookingIds": ["B-101", "B-102"] }
}
```

- `workflowId` or `workflowType`, `participantId`, `callId` and `toolName` are required; a missing one
  returns 400 and nothing is stored.
- `arguments` and `result` are any JSON value and come back exactly as sent. `result` may be left out and
  added later: storing the same `callId` again in the same thread **replaces** the record. It keeps its
  place in the history, so an agent can store the call first and the result after it, and a retried
  activity does not create a duplicate.
- Set `scope` to the topic the conversation is in. History for a topic returns only that topic's records.
- The response is the thread id, as for the other `outbound/*` endpoints.

### Size cap

`arguments` and `result` together may not exceed `Messaging:ToolCallMaxBytes` bytes of JSON (default
`65536`). A larger record returns **413** with `{"error": "Tool-call record exceeds 65536 bytes"}` and
nothing is stored. The server never truncates: the agent trims the result and stores it again.

## Reading tool calls back

`GET /api/agent/conversation/history` takes an optional `includeTypes`: a comma-separated list of
`Chat`, `Tool`, `Reasoning` and `ToolCall` (case-insensitive).

```
GET /api/agent/conversation/history?workflowId=...&participantId=jane@example.com&page=1&pageSize=50&includeTypes=Chat,ToolCall
```

- Each returned message carries its `messageType`. A `ToolCall` message has `toolCallId` set and its
  record in `data`: `{ "callId", "toolName", "arguments", "result" }`. `text` is empty.
- Messages of all requested types come back in one list, newest first, and `pageSize` counts all of them.
- Any other type name returns 400 with `Accepted types: Chat, Tool, Reasoning, ToolCall`.
- Without `includeTypes` the endpoint returns what it always has: chat messages only for a `threadId`
  request, and every type except `ToolCall` for a `workflowId`/`workflowType` + `participantId` request.

## Who can see them

Only agents, through the Agent API, within their own tenant. Every other reader leaves `ToolCall` out
unless it names the type, and none of them does:

- User API REST history, the chat and tenant chat websocket hubs, and the live message stream
- Admin API history and feedback context, and the WebApi messaging service
- Topic lists and counts, unread counts and messaging statistics

A tool-call record cannot be rated through feedback, and storing one does not move its thread up in the
user's thread list.

## Storage

Each record is a `conversation_message` document with `message_type: ToolCall` and `tool_call_id` set.
The partial unique index `thread_tool_call_lookup` on `(tenant_id, thread_id, tool_call_id)` keeps one
record per call id in a thread.

Records expire after `Messaging:ToolCallRetention` (defaults to `Messaging:MessageRetention`, 180 days);
storing a call id again restarts the window. They are deleted with their thread, and are included in
privacy exports and deletions with the participant's other messages. See
[INDEXES_AND_TTL.md](INDEXES_AND_TTL.md).

The server logs the call id and the tool name only, never the arguments or the result.
