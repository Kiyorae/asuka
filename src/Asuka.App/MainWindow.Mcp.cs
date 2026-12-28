using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace Asuka.App;

public sealed partial class MainWindow
{
    private bool _showMcpSettings;
    private FrameworkElement? _lastMcpDot;

    private void UpdateMcpStatus()
    {
        var running = _environment.McpRunning;
        var failed = _environment.McpError is not null;
        var (dot, label) = (running, failed) switch
        {
            (true, false) => (McpRunningDot, "Running"),
            (true, true) => (McpCautionDot, "Running with previous settings"),
            (false, true) => (McpFailedDot, "Server unavailable"),
            _ => (McpOffDot, "Off"),
        };
        if (!ReferenceEquals(_lastMcpDot, dot))
        {
            (_lastMcpDot ?? McpOffDot).Visibility = Visibility.Collapsed;
            dot.Visibility = Visibility.Visible;
            if (_loaded && _lastMcpDot is not null) FluentMotion.Pulse(McpStateIndicator, 1.55f);
            _lastMcpDot = dot;
        }
        var status = running ? $"{label} · {SettingsPage.AccessLabel(_environment.McpAccess)}"
            : failed ? "Server unavailable. Check MCP settings."
            : "Off. Enable the server in settings to connect a trusted local client.";
        ToolTipService.SetToolTip(McpStatusButton, $"Local MCP server · {label}");
        McpFlyoutStatus.Text = status;
        McpFlyoutEndpoint.Visibility = running ? Visibility.Visible : Visibility.Collapsed;
        McpFlyoutEndpoint.Text = FormattableString.Invariant($"http://127.0.0.1:{_environment.McpPort}/mcp");
        AutomationProperties.SetName(McpStatusButton, $"Local MCP server. {status}");
    }

    private void OpenMcpSettings_Click(object sender, RoutedEventArgs args)
    {
        McpStatusFlyout.Hide();
        if (SettingsPageHost.Visibility == Visibility.Visible)
        {
            SettingsPageHost.BringMcpIntoView();
            return;
        }
        _showMcpSettings = true;
        OpenSettings_Click(sender, args);
    }
}
