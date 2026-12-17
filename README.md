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

## Run from source

Install the .NET SDK selected by `global.json`, Windows SDK 10.0.26100, and the Visual Studio C++ build tools. Open `Asuka.slnx`, select `Asuka.App`, and run the **Asuka (Unpackaged)** profile with **Debug | x64**. [.NET SDK configuration](global.json)

Run the repository checks with `./scripts/check.ps1`. To explore the app with sample conversations in a separate workspace, run `./scripts/run-demo.ps1`.

## Project documentation

- Simulated users, bot accounts, conversations, and groups. [Domain model](docs/DOMAIN.md)
- WinUI, SQLite, and the protocol and event boundaries. [Architecture](docs/ARCHITECTURE.md)

Asuka was inspired by Matcha, and Rei for macOS served as a reference for the newer bot protocol integrations. Asuka is licensed under AGPL-3.0-or-later. [Matcha](https://github.com/A-kirami/matcha) · [Rei](https://github.com/Kiyorae/rei) · [License](LICENSE)
