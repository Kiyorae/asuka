# Developing Asuka

## Build from source

Install the [.NET SDK selected by the repository](../global.json), Windows SDK 10.0.26100
and the Visual Studio C++ build tools. Open `Asuka.slnx` in Visual Studio, select
`Asuka.App` as the startup project and run **Asuka (Unpackaged)** with **Debug | x64**.

To build and launch the demo from PowerShell, run the following from the repository root.

```powershell
./scripts/run-demo.ps1
```

The demo starts with Milky. Use `./scripts/run-demo.ps1 -Protocol OneBot11` to try OneBot V11.
Playback and manual messages both produce local protocol events. Changing the protocol
affects subsequent events. The preview starts no bot listener, gateway delivery or webhook.

## Testing

Run `./scripts/check.ps1` to check formatting and native UI usage, build for ARM64 and x64,
and run the tests. To run just the tests, use the following command.

```powershell
dotnet test tests/Asuka.Tests/Asuka.Tests.csproj -p:Platform=x64
```

## Dependencies and distribution

Asuka uses Windows App SDK 2.7.2 (Stable). After changing dependencies, restore the solution
and run `./scripts/update-license-inventory.ps1`. Review the [resolved packages](../licenses/PACKAGES.md)
and [third-party notices](../licenses/README.md), including the
[Windows App SDK distribution terms](../licenses/WindowsAppSDK-LICENSE.txt).
Installed builds include these files under **Settings → About → Components and licenses → Open notices**.

See [Windows distribution](DISTRIBUTION.md) for portable builds, local MSIX signing
and Microsoft Store submission requirements.

## Publishing a preview

Increase only `AsukaVersion` in [Directory.Build.props](../Directory.Build.props) and merge
the change into `main`. Use four numbers, for example `0.1.0.2`. MSBuild stamps both
manifests in the build directory. OneBot and Milky report the assembly version.

After the Windows checks and all four development packages pass, [Auto tag](../.github/workflows/auto-tag.yml)
creates an annotated tag such as `v0.1.0.2` at the tested commit and starts
[Release](../.github/workflows/release.yml). Unchanged versions create no tag. Release
checks the source again, builds portable and MSIX archives for x64 and ARM64 in parallel and verifies the
checksums before publishing an immutable GitHub Release with generated notes.

Before the first release, enable immutable releases, protect `v*` tags against changes
and deletion, and allow GitHub Actions to create tags and dispatch workflows. Set
`RELEASE_IMMUTABILITY_ENABLED=true` and `RELEASE_TAGS_PROTECTED=true` in the `release`
environment once the protections are active. Any required environment approvals still apply.

If tagging succeeded but publishing failed, run **Actions → Release → Run workflow** from
`main` with the existing tag. Leave the optional SHA blank or supply the tagged commit.
Never move a published tag. To change a published build, increase the version again.

## Sentry diagnostics

Asuka includes the public client DSN for `balconyjh/asuka-windows` in `ErrorReporter.cs`. No environment variable is required. To use another project, set `ASUKA_SENTRY_DSN` or `SENTRY_DSN` before launch. The app-specific variable takes precedence. An invalid override or `ASUKA_SENTRY_DSN=off` disables reporting. Keep private credentials out of the repository.

Diagnostics default to on. Turn off **Send redacted diagnostics** in **Settings → Diagnostics & storage** to stop new reports across restarts. This preference is shared by the normal and demo workspaces. Expand the switch row to review the privacy checklist.

Performance sampling is independent per operation at 100% in Debug (`development`) and 10% in Release (`production`). Only completed operations send timings. Disabling diagnostics invalidates in-progress timings, even if reporting resumes before they finish. Reports already queued by the SDK may still arrive.

| Transaction | Timed work |
| --- | --- |
| `workspace.open` | Workspace startup |
| `session.start` | Protocol session startup |
| `chat.open` | Resolve the title and refresh membership and messages for the selected chat |
| `message.send` | Platform send call after validation, without waiting for recipient confirmation |
| `attachment.prepare` | Open the file, store its contents locally and save asset metadata |

Transactions use fixed names, timestamps, generated trace identifiers, release and environment. They carry no conversation, message, account or file identifiers.

Release Health tracks a fresh session per run without a persistent device identifier. Sentry Logs receives fixed event names for startup, window activation, navigation, workspace operations, connection changes, restarts and shutdown. Protocol traffic is counted by protocol, transport and direction. Logs are batched for up to five seconds or 100 entries and flushed on shutdown. Turning off diagnostics discards unsent log batches.

Protocol errors include connection and retry failures, malformed frames, rejected requests, failed replies, gateway failures, delivery failures and background tasks. Repeated failures with the same protocol, transport, direction and failure kind are counted in Logs, with at most one error event per minute per key. Normal cancellations and OneBot asynchronous acknowledgements are excluded.

Reports are always redacted on the device. Error reports include the exception type, Asuka class and method names, available line numbers, release and severity. They exclude exception messages, chat text, local paths, headers, user profiles, attachments and protocol payloads. The local activity log retains its existing details. Enable **Prevent Storing of IP Addresses** on the Sentry project to suppress IP storage. Sentry can still derive country, region and city from the connection. [Sentry documents separate controls for geographic information](https://docs.sentry.io/security-legal-pii/scrubbing/server-side-scrubbing/#geographic-information).
