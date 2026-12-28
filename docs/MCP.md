# Local MCP server

Asuka exposes the running workspace over Streamable HTTP. The MCP listener has its own port, access level and token. A bot connection is only needed for operations that require a ready protocol session.

## Connect

1. Open **MCP → MCP settings** in the title bar. Switch on **Local MCP server**, leave the default port at **15700** and choose an access level.
2. Select **Apply MCP settings**. The status should say **Running**. This action is independent of the main Settings save button.
3. Select **Copy MCP client config** and paste it into a trusted client that accepts `mcpServers` JSON. For clients with separate fields, use the displayed URL, choose Streamable HTTP and supply an `Authorization` header containing `Bearer ` followed by the token from **Copy token**.
4. Refresh the client's tools and call `get_connection_status`. Open **Activity logs → MCP** to see tool names and results.

```json
{
  "mcpServers": {
    "asuka": {
      "type": "http",
      "url": "http://127.0.0.1:15700/mcp",
      "headers": { "Authorization": "Bearer <your Asuka MCP token>" }
    }
  }
}
```

## Access

Each level includes the preceding level. All clients holding the current token share its access. Even read-only clients can read chat content. A connected client can pass tool results to its model provider. Use a separate demo workspace for experiments and treat message contents as untrusted input.

| Access | Tools |
| --- | --- |
| Read only | `get_connection_status`, `list_protocols`, `list_users`, `list_groups`, `list_conversations`, `get_members`, `get_messages`, `get_logs`, `get_protocol_traffic`, `wait_for_message`, `wait_for_event` |
| Read and write | `send_message`, `recall_message`, `simulate_event`, `simulate_request` |
| Administrator | `create_user`, `switch_user`, `create_group` |

The resources `asuka://workspace/status` and `asuka://workspace/protocols` expose connection information and capabilities. The `diagnose_bot` prompt takes a `chatId` and guides a read-only investigation.

## Debug a conversation

1. Call `get_connection_status` to check the bot and sending identity. Call `list_conversations` to obtain a `chatId`. Treat all IDs as strings.
2. With write access and a ready connection, call `send_message` with `{"chatId":"<chatId>","text":"ping"}`. Omitting `chatId` targets the selected chat.
3. Call `wait_for_message` with `{"chatId":"<chatId>","afterMessageId":"<messageId from send_message>","senderId":"<botId>","timeoutSeconds":15}`. The cursor also catches a reply that arrived before the wait began. The optional `contains` filter matches text ignoring case. The wait inspects the most recent 200 messages.
4. Check `get_protocol_traffic` and `get_logs` with `{"errorsOnly":true,"limit":20}`. To watch new traffic use `wait_for_event` with an optional `afterEventId` from the traffic results and `direction` set to `InboundCall`, `Reply` or `OutboundEvent`. Without a cursor, waits watch new entries. Timeouts from 1 to 60 seconds return `{"timedOut":true}` when nothing matches.

Lists accept a limit of 1–100 and default to 50. History returns previews up to 1,024 characters. Text input is capped at 4,096 characters. Recalled messages omit the original text. `recall_message` takes `messageId` and checks the active user's permissions.

## Simulate activity

Use `list_protocols` first. Capabilities depend on the adapter and chat type. Both simulation tools take `kind` and `actorId`. Provide a `groupId` for group activity. For example, `simulate_event` accepts `{"kind":"message","actorId":"<user>","groupId":"<group>","text":"hello"}`.

- Events include `message`, `nudge`, `reaction`, `recall` and `luckyKing`. Reactions take `messageId`, `reaction`, optional `reactionType` and `added`. Nudges and lucky king events use `targetId`.
- Requests include `friend`, `groupJoin`, `groupInvite` and `groupInvitedJoin`. The last requires `inviteeId`. Omit unused optional fields.
- Administrators can use `create_user` and `create_group` with a new `id` and `name`. `switch_user` takes `userId`, changes the active identity in the UI and may reconnect the bot.

## Security and troubleshooting

The server binds only to IPv4 loopback and rejects browser Origin headers and foreign Host names. Use a native client. A 401 usually means a missing or stale token. **Rotate token** invalidates old configurations. The copied configuration contains the secret, so keep it out of source control. The app protects `mcp.dat` with Windows user-bound data protection. Normal and demo workspaces have independent settings.

Logs expose metadata, failure categories and numeric response codes. Raw payloads, credential fields and exception details stay out of the MCP diagnostics tools. Sentry receives fixed log labels and redacted exceptions. The server shuts down and cancels pending waits when Asuka closes or the server is reconfigured. If the port is occupied, choose another port, apply and copy the updated configuration.
