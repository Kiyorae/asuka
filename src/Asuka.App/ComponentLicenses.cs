namespace Asuka.App;

/// <summary>
/// A runtime or shipped native component whose license is linked from the About page.
/// The list intentionally follows the resolved package graph and the native files copied
/// into the MSIX output, rather than listing build-only SDK tools.
/// </summary>
public sealed record ComponentLicense(
    string DisplayName,
    string LicenseName,
    Uri LicenseUri);

internal static class ComponentLicenses
{
    internal static IReadOnlyList<ComponentLicense> All { get; } =
    [
        new(
            "Windows Community Toolkit · Settings controls, Extensions, Helpers and Triggers 8.2.251219",
            "MIT",
            new Uri("https://www.nuget.org/packages/CommunityToolkit.WinUI.Controls.SettingsControls/8.2.251219/license")),
        new(
            "CommunityToolkit.Common 8.2.1",
            "MIT",
            new Uri("https://www.nuget.org/packages/CommunityToolkit.Common/8.2.1/license")),
        new(
            "Model Context Protocol C# SDK · Core, hosting and ASP.NET Core 2.5.0",
            "Apache 2.0 and retained MIT contributions",
            new Uri("https://github.com/modelcontextprotocol/csharp-sdk/blob/4e4544d127659e0966aeaa404c12932cc0e1572f/LICENSE")),
        new(
            "Microsoft.Extensions.AI.Abstractions 11.1.0",
            "MIT",
            new Uri("https://www.nuget.org/packages/Microsoft.Extensions.AI.Abstractions/11.1.0/license")),
        new(
            "Microsoft.Extensions libraries and System.Diagnostics.DiagnosticSource 11.0.1",
            "MIT",
            new Uri("https://www.nuget.org/packages/Microsoft.Extensions.Hosting.Abstractions/11.0.1/license")),
        new(
            "System.Numerics.Tensors 9.0.0",
            "MIT",
            new Uri("https://www.nuget.org/packages/System.Numerics.Tensors/9.0.0/license")),
        new(
            "Sentry .NET 7.1.0",
            "MIT",
            new Uri("https://www.nuget.org/packages/Sentry/7.1.0/license")),
        new(
            "Microsoft Windows App SDK 2.7.2",
            "Microsoft Windows App SDK license terms",
            new Uri("https://www.nuget.org/packages/Microsoft.WindowsAppSDK/2.7.2/license")),
        new(
            "Windows App SDK · Windows ML 2.7.2",
            "Microsoft Software License Terms",
            new Uri("https://www.nuget.org/packages/Microsoft.WindowsAppSDK.ML/2.7.2/license")),
        new(
            "Microsoft.Windows.AI.MachineLearning 2.5.103",
            "Microsoft Windows ML Runtime terms",
            new Uri("https://www.nuget.org/packages/Microsoft.Windows.AI.MachineLearning/2.5.103/license")),
        new(
            "Windows SDK .NET projections",
            "Microsoft Windows SDK terms",
            new Uri("https://aka.ms/WinSDKLicenseURL")),
        new(
            ".NET 10 and Windows Desktop runtimes",
            "MIT",
            new Uri("https://github.com/dotnet/runtime/blob/main/LICENSE.TXT")),
        new(
            "ASP.NET Core 10 runtime",
            "MIT",
            new Uri("https://github.com/dotnet/aspnetcore/blob/main/LICENSE.txt")),
        new(
            "Microsoft.Data.Sqlite and Microsoft.Data.Sqlite.Core 10.0.11",
            "MIT",
            new Uri("https://github.com/dotnet/dotnet/blob/e2f47b0110ed922f21a1522da67279133ce28f32/src/efcore/LICENSE.txt")),
        new(
            "SQLitePCLRaw 2.1.12",
            "Apache License 2.0",
            new Uri("https://github.com/ericsink/SQLitePCL.raw/blob/v2.1.12/LICENSE.TXT")),
        new(
            "SQLite e_sqlite3 native library",
            "Public domain",
            new Uri("https://sqlite.org/copyright.html")),
        new(
            "Skype SILK SDK 1.0.9.6",
            "BSD-style license",
            new Uri("https://github.com/kn007/silk-v3-decoder/blob/507be6bca8ce1fb977a061481f1d79e8c610e309/silk/interface/SKP_Silk_SDK_API.h#L1-L35")),
        new(
            "Microsoft WebView2 SDK (transitive Windows App SDK payload)",
            "BSD 3-Clause license",
            new Uri("https://www.nuget.org/packages/Microsoft.Web.WebView2/1.0.3719.77/license")),
    ];
}
