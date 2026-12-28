using System.Globalization;
using Asuka.Mcp;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Asuka.App;

public sealed partial class SettingsPage
{
    private bool _mcpBusy;

    internal static string AccessLabel(McpAccess access) => access switch
    {
        McpAccess.ReadOnly => "Read only",
        McpAccess.ReadWrite => "Read and write",
        McpAccess.Admin => "Administrator",
        _ => throw new ArgumentOutOfRangeException(nameof(access)),
    };

    internal void BringMcpIntoView()
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_disposed || Visibility != Visibility.Visible) return;
            McpAccessExpander.IsExpanded = true;
            SettingsEditor.UpdateLayout();
            var top = McpSection.TransformToVisual(SettingsEditor).TransformPoint(default).Y;
            SettingsEditor.ChangeView(null, Math.Max(0, SettingsEditor.VerticalOffset + top - 8), null, true);
            McpEnabledSwitch.Focus(FocusState.Programmatic);
        });
    }

    private void InitializeMcp(AppEnvironment environment)
    {
        if (_mcpBusy) return;
        McpAccessBox.ItemsSource = Enum.GetValues<McpAccess>().Select(AccessLabel).ToArray();
        McpFeedback.IsOpen = false;
        RefreshMcp(environment, loadDraft: true);
    }

    private void RefreshMcp(AppEnvironment environment, bool loadDraft)
    {
        if (loadDraft)
        {
            McpEnabledSwitch.IsOn = environment.McpEnabled;
            McpPortBox.Text = environment.McpPort.ToString(CultureInfo.InvariantCulture);
            McpAccessBox.SelectedIndex = (int)environment.McpAccess;
        }

        var state = environment.McpRunning ? "Running" : environment.McpEnabled ? "Stopped" : "Disabled";
        McpStatusText.Text = $"{state} · {AccessLabel(environment.McpAccess)}";
        McpEndpointText.Text = FormattableString.Invariant($"http://127.0.0.1:{environment.McpPort}/mcp");
        var hasToken = !string.IsNullOrWhiteSpace(environment.McpToken);
        McpTokenMask.Text = hasToken ? "••••••••••••" : "Apply settings to generate a token.";
        McpCopyButton.IsEnabled = McpConfigButton.IsEnabled = hasToken;
        McpRotateButton.IsEnabled = hasToken;
        if (!string.IsNullOrWhiteSpace(environment.McpError))
        {
            ShowMcpFeedback("MCP reported an error. Check the port and apply again.", InfoBarSeverity.Error);
        }
    }

    private async void McpApply_Click(object sender, RoutedEventArgs e)
    {
        if (_disposed || _mcpBusy) return;
        if (!int.TryParse(McpPortBox.Text, NumberStyles.None, CultureInfo.InvariantCulture, out var port)
            || port is < 1 or > 65535)
        {
            ShowMcpFeedback("Enter a port from 1 to 65535.", InfoBarSeverity.Warning);
            McpPortBox.Focus(FocusState.Programmatic);
            return;
        }
        var access = (McpAccess)McpAccessBox.SelectedIndex;
        if (!Enum.IsDefined(access))
        {
            ShowMcpFeedback("Choose an access level.", InfoBarSeverity.Warning);
            return;
        }

        await UpdateMcpAsync(McpEnabledSwitch.IsOn, port, access, rotateToken: false);
    }

    private async void McpRotate_Click(object sender, RoutedEventArgs e)
    {
        if (_disposed || _mcpBusy || _environment is not { } environment) return;
        var dialog = new ContentDialog
        {
            XamlRoot = RootGrid.XamlRoot,
            RequestedTheme = RootGrid.ActualTheme,
            Title = "Rotate the MCP token?",
            Content = "The current token will stop working. Update every connected client with the new token. Pending settings will stay unapplied.",
            PrimaryButtonText = "Rotate token",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
        };
        try
        {
            if (await dialog.ShowAsync() != ContentDialogResult.Primary || _disposed || _mcpBusy) return;
        }
        catch (System.Runtime.InteropServices.COMException)
        {
            if (!_disposed) ShowMcpFeedback("Could not open the confirmation dialog.", InfoBarSeverity.Error);
            return;
        }

        await UpdateMcpAsync(environment.McpEnabled, environment.McpPort, environment.McpAccess, rotateToken: true);
    }

    private async Task UpdateMcpAsync(bool enabled, int port, McpAccess access, bool rotateToken)
    {
        if (_environment is not { } environment) return;
        _mcpBusy = true;
        McpFeedback.IsOpen = false;
        McpEnabledSwitch.IsEnabled = McpPortBox.IsEnabled = McpAccessBox.IsEnabled = false;
        McpApplyButton.IsEnabled = McpRotateButton.IsEnabled = false;
        McpCopyButton.IsEnabled = McpConfigButton.IsEnabled = false;
        var completed = false;
        try
        {
            await environment.ConfigureMcpAsync(enabled, port, access, rotateToken);
            completed = true;
        }
        catch (Exception)
        {
            // Host and storage exceptions may contain credentials. Only show fixed messages.
            if (!_disposed) ShowMcpFeedback("Could not update MCP. Check the applied settings and retry.", InfoBarSeverity.Error);
        }
        finally
        {
            _mcpBusy = false;
            if (!_disposed)
            {
                McpEnabledSwitch.IsEnabled = McpPortBox.IsEnabled = McpAccessBox.IsEnabled = true;
                McpApplyButton.IsEnabled = true;
                RefreshMcp(environment, loadDraft: !rotateToken);
            }
        }

        if (completed && !_disposed && string.IsNullOrWhiteSpace(environment.McpError))
        {
            ShowMcpFeedback(rotateToken ? "Token rotated. Update your clients." : "MCP settings applied.", InfoBarSeverity.Success);
        }
    }

    private void McpCopy_Click(object sender, RoutedEventArgs e)
    {
        if (_disposed || _mcpBusy || _environment is not { } environment) return;
        var config = ReferenceEquals(sender, McpConfigButton);
        if (TryCopySecret(() => config ? environment.GetMcpClientConfig() : environment.McpToken))
        {
            ShowMcpFeedback(config ? "Client configuration copied." : "Token copied.", InfoBarSeverity.Success);
            return;
        }

        ShowMcpFeedback("Could not copy to the clipboard. Try again.", InfoBarSeverity.Error);
    }

    private void ShowMcpFeedback(string message, InfoBarSeverity severity)
    {
        McpFeedback.Severity = severity;
        McpFeedback.Message = message;
        McpFeedback.IsOpen = true;
    }
}
