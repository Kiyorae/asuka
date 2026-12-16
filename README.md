# Asuka for Windows

Asuka is a local messaging simulator for bot developers. Use the native Windows client to send a message as a simulated user, then watch a connected bot receive it and reply. Choose a bot protocol from the workspace settings.

- [Domain model](docs/DOMAIN.md) covers identities, conversations and membership.
- [Architecture](docs/ARCHITECTURE.md) covers project boundaries, event delivery and storage.

## Run from source

Use Windows 11 24H2 or later, the .NET SDK selected by [global.json](global.json), Windows SDK 10.0.26100 and the Visual Studio C++ build tools. Open `Asuka.slnx`, select `Asuka.App` and run the **Asuka (Unpackaged)** profile with **Debug | x64**. In Settings, choose a bot account and protocol, then start the local service. For a local smoke test, select OneBot V11 and forward WebSocket. Point the bot at `ws://127.0.0.1:5700` and use the access token shown in Settings.

Run the repository checks with `./scripts/check.ps1`. For an unsigned development install, select the CI run for the intended commit, compare the MSIX SHA-256 with the run summary, and follow the bundled instructions from Administrator PowerShell. [Windows builds](https://github.com/Kiyorae/asuka/actions/workflows/ci.yml)

Asuka was inspired by [Matcha](https://github.com/A-kirami/matcha) and is licensed under AGPL-3.0-or-later. [License](LICENSE)
