# Asuka for Windows

Asuka is a native Windows app for developing and debugging chat bots. Connect your bot framework to a local endpoint, send messages as simulated users, and inspect the events and API calls as they happen. You can create groups and manage their members in the same workspace.

![Asuka for Windows in demo mode, showing a Milky group chat with an image, a quoted bot reply, and the Members button](docs/asuka-windows.png)

## Download

Windows 11 24H2 or later is required. Successful CI runs publish unsigned MSIX development builds for x64 and ARM64. Open the run for the commit you want and download the artifact for your architecture. [Windows builds](https://github.com/Kiyorae/asuka/actions/workflows/ci.yml?query=branch%3Amain)

Extract the artifact and compare the MSIX SHA-256 with the value in the run summary. Follow the included `README-Windows.txt` to install it from Administrator PowerShell.

## Supported protocols

| Protocol | Local connection |
| --- | --- |
| OneBot V11 | Forward or reverse WebSocket, or HTTP API |
| OneBot V12 | Forward or reverse WebSocket, or HTTP API |
| Milky 1.3 | HTTP API at `/api/<action>`, an event stream at `/event` over WebSocket or SSE, and optional webhooks |
| QQ Official Bot API | App token exchange and a JSON gateway for group and direct messages or guild events |
| Discord API v10 | Bot REST API at `/api/v10` and an uncompressed JSON gateway |
| Feishu | Tenant token exchange, IM v1 REST API, and a Protobuf WebSocket connection |

## Connect a bot

1. In **Settings**, choose a bot account and protocol. Start the service with the local credentials shown there.
2. Point your framework's adapter at the address shown in Settings. For a first test, select **OneBot V11** with forward WebSocket. Connect the adapter to `ws://127.0.0.1:5700` using the matching access token.
3. Send a message as a simulated user. Watch the bot's reply in the chat and inspect request and event traffic in the app.

For a reverse OneBot connection, run the adapter as the WebSocket listener and point Asuka at it. The default paths are `/onebot/v11/ws` and `/onebot/v12/ws`.

## Connect an MCP client

Open **MCP → MCP settings** in the title bar, enable the local server and choose **Apply MCP settings**. The default endpoint is `http://127.0.0.1:15700/mcp`. Use **Copy MCP client config** to connect a trusted Streamable HTTP client. The copied JSON includes a private bearer token. The server starts disabled and defaults to read-only access. [MCP tools, permissions and examples](docs/MCP.md)

## Run from source

Install the .NET SDK selected by `global.json`, Windows SDK 10.0.26100, and the Visual Studio C++ build tools. Open `Asuka.slnx`, select `Asuka.App`, and run the **Asuka (Unpackaged)** profile with **Debug | x64**. [.NET SDK configuration](global.json)

The app uses Windows App SDK `2.7.2` (Stable). The activity log uses a virtualized WinUI ListView with sortable, resizable columns.

Run the repository checks with `./scripts/check.ps1`. To explore the app with sample conversations in a separate workspace, run `./scripts/run-demo.ps1`.

In demo mode, **Protocol inspector**, **Activity logs** and the inline console show locally encoded outbound events for playback and manual messages. Switching protocols changes the encoder for subsequent events. No bot listener, gateway delivery or webhook is started for the preview.

## Sentry diagnostics

Asuka includes the public client DSN for `balconyjh/asuka-windows` in `ErrorReporter.cs`. No environment variable is required. To use another project, set `ASUKA_SENTRY_DSN` or `SENTRY_DSN` before launch. The app-specific variable takes precedence. An invalid override or `ASUKA_SENTRY_DSN=off` disables reporting. Keep credentials, CLI tokens and one-time handoff codes out of the repository.

Diagnostics default to on. Switch them off in **Settings → About** to stop new reports across restarts. This preference is shared by the normal and demo workspaces. Asuka samples the duration of workspace and protocol startup at 100% in Debug (`development`) and 10% in Release (`production`).

Release Health tracks a fresh session per run without a persistent device identifier. Sentry Logs receives fixed event names for startup, window activation, navigation, workspace operations, connection changes, restarts and shutdown. Protocol traffic is counted by protocol, transport and direction. Logs are batched for up to five seconds or 100 entries and flushed on shutdown. Turning off diagnostics discards unsent log batches.

Protocol errors include connection and retry failures, malformed frames, rejected requests, failed replies, gateway failures, delivery failures and background tasks. Repeated failures with the same protocol, transport, direction and failure kind are counted in Logs, with at most one error event per minute per key. Normal cancellations and OneBot asynchronous acknowledgements are excluded.

Reports are always redacted on the device. Error reports include the exception type, Asuka class and method names, available line numbers, release and severity. They exclude exception messages, chat text, local paths, headers, user profiles, attachments and protocol payloads. The local activity log retains its existing details. Enable **Prevent Storing of IP Addresses** on the Sentry project to suppress IP storage. Sentry can still derive country, region and city from the connection. [Sentry documents separate controls for geographic information](https://docs.sentry.io/security-legal-pii/scrubbing/server-side-scrubbing/#geographic-information).

## Project documentation

- Simulated users, bot accounts, conversations, and groups. [Domain model](docs/DOMAIN.md)
- WinUI, SQLite, and the protocol and event boundaries. [Architecture](docs/ARCHITECTURE.md)

## Sponsor

<a href="https://sentry.io/">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="docs/sentry-light.svg">
    <img src="docs/sentry-dark.svg" width="168" alt="Sentry">
  </picture>
</a>

Thanks to Sentry for providing error monitoring for Asuka through its Open-Source Sponsorship Plan.

## License and acknowledgements

Asuka is licensed under [AGPL-3.0-or-later](LICENSE). Dependencies retain their own terms. See the [third-party notices](licenses/README.md) and [resolved NuGet inventory](licenses/PACKAGES.md). Installed builds include the same notices under **Settings → About → Components and licenses → Open notices**.

Review the [Windows App SDK distribution terms](licenses/WindowsAppSDK-LICENSE.txt) before publishing builds.

[Matcha](https://github.com/A-kirami/matcha) inspired Asuka. [Rei for macOS](https://github.com/Kiyorae/rei) served as a reference for bot protocol integrations and diagnostics.
