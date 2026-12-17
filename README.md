# Asuka for Windows

Asuka is a native Windows app for developing and debugging chat bots. Connect your bot framework to a local endpoint, send messages as simulated users, and inspect the events and API calls as they happen. You can create groups and manage their members in the same workspace.

## Download

Windows 11 24H2 or later is required. Successful CI runs publish unsigned MSIX development builds for x64 and ARM64. Open the run for the commit you want and download the artifact for your architecture. [Windows builds](https://github.com/Kiyorae/asuka/actions/workflows/ci.yml?query=branch%3Amain)

Extract the artifact and compare the MSIX SHA-256 with the value in the run summary. Follow the included `README-Windows.txt` to install it from Administrator PowerShell.

## Run from source

Install the .NET SDK selected by `global.json`, Windows SDK 10.0.26100, and the Visual Studio C++ build tools. Open `Asuka.slnx`, select `Asuka.App`, and run the **Asuka (Unpackaged)** profile with **Debug | x64**. [.NET SDK configuration](global.json)

In Settings, choose a bot account and protocol, then start the local service. For a local smoke test, select OneBot V11 and forward WebSocket. Point the bot at `ws://127.0.0.1:5700` and use the access token shown in Settings.

Run the repository checks with `./scripts/check.ps1`. To explore the app with sample conversations in a separate workspace, run `./scripts/run-demo.ps1`.

## Project documentation

- Simulated users, bot accounts, conversations, and groups. [Domain model](docs/DOMAIN.md)
- WinUI, SQLite, and the protocol and event boundaries. [Architecture](docs/ARCHITECTURE.md)

Asuka was inspired by Matcha, and Rei for macOS served as a reference for the newer bot protocol integrations. Asuka is licensed under AGPL-3.0-or-later. [Matcha](https://github.com/A-kirami/matcha) · [Rei](https://github.com/Kiyorae/rei) · [License](LICENSE)
