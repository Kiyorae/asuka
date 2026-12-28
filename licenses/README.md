# Asuka licenses and third-party notices

Asuka uses [GNU AGPL version 3 or later](../LICENSE). That license covers Asuka's own code. Each dependency retains its own terms. The files in this directory preserve upstream license and notice text, including copyright statements and exceptions.

**Release review.** Section 3 of the [Windows App SDK license](WindowsAppSDK-LICENSE.txt) covers redistribution of files included by the NuGet package, including self-contained deployments. Review the distribution requirements and restrictions before shipping.

## Application components

The [NuGet inventory](PACKAGES.md) lists individual package IDs, versions and declared licenses, including transitive and build dependencies. Identical upstream notices shared by multiple packages are included once.

| Component | Terms and notices |
| --- | --- |
| Windows App SDK 2.7.2, including WinUI, Foundation, Base, Runtime, AI, DWrite, InteractiveExperiences, Search and Widgets | [SDK license](WindowsAppSDK-LICENSE.txt) · [Windows App SDK notices](WindowsAppSDK-NOTICE.txt) · [WinUI notices](WinUI-NOTICE.txt) |
| Microsoft.WindowsAppSDK.ML 2.7.2 | [Windows App SDK and Windows ML terms](WindowsAppSDK-ML-LICENSE.txt) |
| Microsoft.Windows.AI.MachineLearning 2.5.103, including the native ML payload | [Windows ML Runtime terms](WindowsML-LICENSE.txt) · [third-party notices](WindowsML-NOTICES.txt) |
| Microsoft.Web.WebView2 1.0.3719.77, included transitively in the Windows SDK payload | [BSD-3-Clause](WebView2-LICENSE.txt) · [notice](WebView2-NOTICE.txt) |
| .NET 10 and ASP.NET Core 10, runtime pack snapshot 10.0.15 | [MIT](DotNet-MIT.txt) · [.NET notices](DotNet-NOTICES.txt) · [ASP.NET Core notices](AspNetCore-NOTICES.txt) |
| Windows Desktop runtime pack 10.0.15 | [MIT](WindowsDesktop-MIT.txt) |
| Microsoft.Extensions packages and System.Diagnostics.DiagnosticSource 11.0.1 | [MIT](DotNet-MIT.txt) · [notices](DotNet-11-NOTICES.txt) |
| System.Numerics.Tensors 9.0.0 | [MIT](DotNet-MIT.txt) · [notices](Tensors-NOTICES.txt) |
| Microsoft.Extensions.AI.Abstractions 11.1.0 | [MIT](Extensions-AI-MIT.txt) · [notices](Extensions-AI-NOTICES.txt) |
| Windows Community Toolkit SettingsControls, Extensions, Helpers and Triggers 8.2.251219 | [MIT](CommunityToolkit-WinUI-MIT.txt) |
| CommunityToolkit.Common 8.2.1 | [MIT](CommunityToolkit-Common-MIT.txt) · [notices](CommunityToolkit-Common-NOTICES.txt) |
| ModelContextProtocol, ModelContextProtocol.Core and ModelContextProtocol.AspNetCore 2.5.0 | [Apache-2.0 with retained MIT contributions](MCP-LICENSE.txt) · [third-party notices](MCP-NOTICES.txt). The upstream license explains the transition and the separate documentation license. |
| Sentry .NET 7.1.0 | [MIT](Sentry-MIT.txt) |
| Microsoft.Data.Sqlite and Microsoft.Data.Sqlite.Core 10.0.11 | [MIT](EFCore-MIT.txt) |
| SQLitePCLRaw 2.1.12, including bundle, core, provider and native packaging | [Apache-2.0](SQLitePCLRaw-LICENSE.txt) · [notices](SQLitePCLRaw-NOTICE.txt) |
| SQLite engine inside e_sqlite3 | [Public domain dedication](https://sqlite.org/copyright.html) · [bundled notices](SQLitePCLRaw-NOTICE.txt) |
| Skype SILK SDK 1.0.9.6 | [Skype license](Skype-SILK.txt) · [pinned source](https://github.com/kn007/silk-v3-decoder/tree/507be6bca8ce1fb977a061481f1d79e8c610e309/silk). See its patent disclaimer. |

## Development and test tools

- Microsoft.Windows.SDK.NET.Ref 10.0.26100.57 supplies Windows projections. The optional showcase video encoder pins 10.0.26100.84. See the [Windows SDK terms](https://aka.ms/WinSDKLicenseURL). The build and packaging tools have their own entries in the NuGet inventory.
- MSTest, Microsoft.Testing.Platform and the test adapters are test dependencies. Microsoft.Testing.Extensions.CodeCoverage carries its own [Microsoft license](https://www.nuget.org/packages/Microsoft.Testing.Extensions.CodeCoverage/18.1.0/license).
- The showcase generator uses [Python](https://docs.python.org/3/license.html), [Pillow 12.3.0](https://github.com/python-pillow/Pillow/blob/12.3.0/LICENSE) and an external [FFmpeg](https://ffmpeg.org/legal.html) executable. FFmpeg terms depend on the build configuration. The generator does not bundle these tools.
- CI uses GitHub Actions [checkout](https://github.com/actions/checkout/blob/main/LICENSE), [setup-dotnet](https://github.com/actions/setup-dotnet/blob/main/LICENSE), [upload-artifact](https://github.com/actions/upload-artifact/blob/main/LICENSE) and [download-artifact](https://github.com/actions/download-artifact/blob/main/LICENSE). The workflow files pin the revisions.

## Asset provenance

The demo sound is a synthetic 400 Hz tone. The SILK fixture uses the pinned Skype SDK. The animated logo and videos derive from the app artwork. The repository has no separate attribution or license record for `Akame.png`. Confirm its provenance and permission for reuse before distributing the artwork or derivatives. Generation details are in `src/Asuka.App/Assets/Showcase/manifest.json` in the repository and `Assets/Showcase/manifest.json` in the app.

## Updating the inventory

After `dotnet restore Asuka.slnx -p:Platform=x64`, run `./scripts/update-license-inventory.ps1` from the repository root. Use `-Check` to compare without writing. Review changes to package and runtime versions, refresh the upstream texts and update the About page when needed. The script updates the NuGet table only.

Texts come from restored packages or the corresponding upstream revisions for [MCP](https://github.com/modelcontextprotocol/csharp-sdk/tree/4e4544d127659e0966aeaa404c12932cc0e1572f), [Sentry](https://github.com/getsentry/sentry-dotnet/tree/0931bd658ab65ff0744a19b23007108918970bab), [EF Core](https://github.com/dotnet/dotnet/tree/e2f47b0110ed922f21a1522da67279133ce28f32/src/efcore), [Extensions](https://github.com/dotnet/extensions/tree/ec513f282588f3913b27da41b51bca01c333b3a7) and [SQLitePCLRaw](https://github.com/ericsink/SQLitePCL.raw/tree/v2.1.12).
