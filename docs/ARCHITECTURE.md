# Architecture

| Project | Responsibility |
| --- | --- |
| [Asuka.App](../src/Asuka.App/AppEnvironment.cs) | Native WinUI client. Owns the workspace, selected identities and session lifetime. Refreshes views from store changes. |
| [Asuka.Core](../src/Asuka.Core/Services/PlatformService.cs) | Domain model, permission checks, SQLite transactions and domain events. Both the UI and protocol adapters call this layer. |
| [Asuka.Mcp](../src/Asuka.Mcp/McpHost.cs) | Loopback Streamable HTTP server. Registers the tools allowed by the current access level and authenticates requests. The [workspace adapter](../src/Asuka.App/AppEnvironment.Mcp.cs) dispatches calls on the WinUI thread and serializes mutations. |
| [Asuka.Protocols](../src/Asuka.Protocols/ProtocolSession.cs) | Translates protocol requests and domain events. Manages HTTP, WebSocket and webhook connections for the selected adapter. |

## From a group change to a bot event

When an owner removes a member, the platform checks the operator's role and records the change in SQLite. A removed bot can still receive its own departure. After commit, the platform publishes account-scoped domain events. Each active session encodes the events its protocol supports. [Group storage](../src/Asuka.Core/Storage/AsukaStore.GroupNotifications.cs) · [Domain events](../src/Asuka.Core/Models/DomainEvent.cs)

## Storage and process boundaries

SQLite holds users, rosters and message history. Attachments live in a content-addressed asset store. Packaged and unpackaged launches resolve their own data paths, and showcase mode uses a separate workspace. Protocol listeners default to loopback. Simulated accounts and local files stay inside the workspace boundary. The Windows client keeps saved connection secrets in Password Vault. [Storage paths](../src/Asuka.App/AppStoragePaths.cs) · [Asset store](../src/Asuka.Core/Storage/AssetStore.cs)

Legacy SILK audio is decoded by a bundled helper process built from the Skype SILK SDK 1.0.9.6. The showcase uses synthetic audio and artwork derived from `Akame.png`. The repository has no separate attribution or license record for that artwork. [Pinned SDK source](https://github.com/kn007/silk-v3-decoder/tree/507be6bca8ce1fb977a061481f1d79e8c610e309/silk) · [SDK license](../native/Asuka.SilkDecoder/LICENSE.txt) · [Showcase asset provenance](../src/Asuka.App/Assets/Showcase/manifest.json)
