# Asuka for Windows

[![CI](https://github.com/Kiyorae/asuka/actions/workflows/ci.yml/badge.svg)](https://github.com/Kiyorae/asuka/actions/workflows/ci.yml)

Test your chatbot on Windows without a real account. Send a message as one group member,
switch to another, and see how your bot responds. If a reply looks wrong, open the activity
log to see the event your bot received and the API calls it made.

[Download a Windows build](https://github.com/Kiyorae/asuka/actions/workflows/ci.yml?query=branch%3Amain) · [Try the demo](#try-the-demo) · [Connect your bot](#connect-your-bot) · [Build from source](docs/DEVELOPMENT.md)

[![A Milky group chat in Asuka with an image and a quoted reply](docs/asuka-windows.png)](docs/asuka-windows.png)

Asuka simulates parts of OneBot V11 and V12, Milky 1.3, the QQ Official Bot API, Discord v10
and Feishu. Behavior can differ from the live services. Check your bot against the real
platform before deploying it.

## Download

Choose **x64** (Intel or AMD) or **ARM64** (Windows on Arm). Both builds require
**Windows 11 24H2 or later**.

Open [Releases](https://github.com/Kiyorae/asuka/releases) or sign in to GitHub and
scroll to **Artifacts** in the latest successful [CI run](https://github.com/Kiyorae/asuka/actions/workflows/ci.yml?query=branch%3Amain).

- **Portable** (`-portable.zip`) — extract the entire ZIP and open `Asuka.exe`.
  Your workspace stays on this PC under `%LOCALAPPDATA%\Asuka`.
- **MSIX** (`-unsigned.zip` or `unsigned-dev` in CI) — extract the ZIP and follow
  `README-Windows.txt` in an Administrator PowerShell window.

Both previews are unsigned. Verify the ZIP against the release’s `SHA256SUMS`.
For CI builds, the run summary lists the hash of the portable ZIP or the extracted MSIX.

## Try the demo

Open **Settings → General**, turn on **Demo mode**, then choose **Save and restart**.
Asuka opens a separate workspace with sample conversations. Switching workspaces clears
unsent drafts.

Switch between **Group** and **Private**, or pause playback and send a message yourself.
Open **Activity logs** and filter by **Protocol traffic** to see the event Asuka would send
to a bot. The demo generates these events locally. You don’t need a bot running.

Turn off **Demo mode** and choose **Save and restart** to return to your own workspace.

## Connect your bot

For a first test, let Asuka listen for a OneBot V11 WebSocket connection.

1. In **Settings → Accounts**, choose a **Sending identity** and a different **Bot account**.
2. Under **Connection**, select **OneBot V11** and **WebSocket server**. Copy the **Access token** and choose **Save**.
3. Press **Ctrl+Shift+K** to connect. In your bot framework, point the OneBot adapter at
   the address shown under **Network endpoint** (default `ws://127.0.0.1:5700`) and use the same token.
4. Open a group or create one with **Ctrl+Shift+N**. Send a command your bot understands.
   To try it as someone else, select **Current user** in the sidebar and switch accounts.

If the bot stays silent, press **Ctrl+Alt+L** to open **Activity logs**. Filter by
**Protocol traffic** to check for the outgoing message event and any requests from the bot.

<details>
<summary>Connection options for each protocol</summary>

| Protocol | Local connection |
| --- | --- |
| OneBot V11 | Forward or reverse WebSocket, or HTTP API |
| OneBot V12 | Forward or reverse WebSocket, or HTTP API |
| Milky 1.3 | HTTP API at `/api/<action>`, an event stream at `/event` over WebSocket or SSE, and optional webhooks |
| QQ Official Bot API | App token exchange and a JSON gateway for group and direct messages or guild events |
| Discord API v10 | Bot REST API at `/api/v10` and an uncompressed JSON gateway |
| Feishu | Tenant token exchange, IM v1 REST API, and a Protobuf WebSocket connection |

For a reverse OneBot connection, run the adapter as the WebSocket listener and point Asuka at it. The default paths are `/onebot/v11/ws` and `/onebot/v12/ws`.

</details>

## Connect an MCP client

Use an MCP client to inspect a conversation or check the bot’s connection. Open
**MCP → MCP settings** in the title bar to enable the local server. It starts disabled
and defaults to read-only access. [Set up a client and explore the available tools](docs/MCP.md).

## Diagnostics

Asuka sends redacted errors, app events, protocol activity counts and sampled performance timings
to Sentry by default. Reports exclude chat text, credentials, file paths and raw payloads.
Sentry may infer your approximate location from the connection.

To opt out in both workspaces, turn off **Send redacted diagnostics** under
**Settings → Diagnostics & storage**. Expand the same row for the privacy checklist. [What gets reported](docs/DEVELOPMENT.md#sentry-diagnostics)

## Project links

[Development and testing](docs/DEVELOPMENT.md) · [Architecture](docs/ARCHITECTURE.md) · [Users and groups](docs/DOMAIN.md) · [Security](SECURITY.md) · [Third-party notices](licenses/README.md)

## Sponsor

<a href="https://sentry.io/">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="docs/sentry-light.svg">
    <img src="docs/sentry-dark.svg" width="168" alt="Sentry">
  </picture>
</a>

Thanks to Sentry for providing error monitoring for Asuka through its Open-Source Sponsorship Plan.

## License and acknowledgements

Asuka is licensed under [AGPL-3.0-or-later](LICENSE). [Matcha](https://github.com/A-kirami/matcha)
inspired the project. [Rei for macOS](https://github.com/Kiyorae/rei) helped shape Asuka’s
bot integrations and diagnostics.
