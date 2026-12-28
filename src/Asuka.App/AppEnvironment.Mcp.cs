using System.Text.Json;
using System.Text.Json.Nodes;
using Asuka.Mcp;
using Windows.Security.Cryptography;
using Windows.Security.Cryptography.DataProtection;

namespace Asuka.App;

public sealed partial class AppEnvironment : IMcpWorkspace
{
    private sealed record McpSettings(bool Enabled, int Port, McpAccess Access, string Token);

    private readonly SemaphoreSlim _mcpConfiguration = new(1, 1);
    private readonly SemaphoreSlim _mcpMutations = new(1, 1);
    private McpHost? _mcpHost;
    private McpSettings _mcpSettings = new(false, 15700, McpAccess.ReadOnly, string.Empty);
    private bool _mcpClosing;
    internal event Action? McpStateChanged;
    private string McpSettingsPath => Path.Combine(Path.GetDirectoryName(_preferencesPath)!, "mcp.dat");
    internal bool McpEnabled => _mcpSettings.Enabled;
    internal bool McpRunning => _mcpHost is not null;
    internal int McpPort => _mcpSettings.Port;
    internal McpAccess McpAccess => _mcpSettings.Access;
    internal string McpToken => _mcpSettings.Token;
    internal string? McpError { get; private set; }

    internal string GetMcpClientConfig() => JsonSerializer.Serialize(new
    {
        mcpServers = new
        {
            asuka = new
            {
                type = "http",
                url = FormattableString.Invariant($"http://127.0.0.1:{McpPort}/mcp"),
                headers = new { Authorization = $"Bearer {McpToken}" },
            },
        },
    });

    private async Task InitializeMcpHostAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(McpSettingsPath)) return;
        await _mcpConfiguration.WaitAsync(cancellationToken);
        try
        {
            if (_mcpClosing) return;
            if (new FileInfo(McpSettingsPath).Length > 16384) throw new InvalidDataException();
            var data = CryptographicBuffer.CreateFromByteArray(await File.ReadAllBytesAsync(McpSettingsPath, cancellationToken));
            var clear = await new DataProtectionProvider().UnprotectAsync(data);
            CryptographicBuffer.CopyToByteArray(clear, out var bytes);
            var settings = JsonSerializer.Deserialize<McpSettings>(bytes);
            if (settings is null || settings.Port is < 1 or > 65535 || !Enum.IsDefined(settings.Access)
                || settings.Token is not { Length: 43 }) throw new InvalidDataException();
            _mcpSettings = settings;
            if (settings.Enabled)
                _mcpHost = await StartMcpAsync(settings, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception error)
        {
            McpFailure("Startup failed", error);
        }
        finally
        {
            _mcpConfiguration.Release();
            McpStateChanged?.Invoke();
        }
    }

    private async Task<McpHost> StartMcpAsync(McpSettings settings, CancellationToken cancellationToken)
    {
        var host = await McpHost.StartAsync(settings.Port, settings.Token, settings.Access, this, cancellationToken);
        AddLog("MCP", "Started", $"Loopback port {settings.Port} · {settings.Access}");
        return host;
    }

    private async Task SaveMcpAsync(McpSettings settings)
    {
        // Bind the whole configuration (including permissions) to this Windows account.
        var clear = CryptographicBuffer.CreateFromByteArray(JsonSerializer.SerializeToUtf8Bytes(settings));
        var encrypted = await new DataProtectionProvider("LOCAL=user").ProtectAsync(clear);
        CryptographicBuffer.CopyToByteArray(encrypted, out var data);
        var temporary = $"{McpSettingsPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            await File.WriteAllBytesAsync(temporary, data);
            File.Move(temporary, McpSettingsPath, true);
        }
        finally { File.Delete(temporary); }
    }

    internal async Task ConfigureMcpAsync(bool enabled, int port, McpAccess access, bool rotateToken)
    {
        if (port is < 1 or > 65535 || !Enum.IsDefined(access)) throw new ArgumentException("Invalid MCP settings.");
        await _mcpConfiguration.WaitAsync();
        try
        {
            ObjectDisposedException.ThrowIf(_mcpClosing || _disposed, this);
            var previous = _mcpSettings;
            var next = new McpSettings(enabled, port, access,
                rotateToken || McpToken.Length == 0 ? AppPreferences.CreateAccessToken() : McpToken);
            var wasRunning = McpRunning;
            McpError = null;
            if (next == previous && enabled == wasRunning) return;
            await StopMcpHostAsync();
            try
            {
                if (enabled) _mcpHost = await StartMcpAsync(next, CancellationToken.None);
                await SaveMcpAsync(next);
                _mcpSettings = next;
                AddLog("MCP", rotateToken ? "Token rotated" : "Settings applied", access.ToString());
            }
            catch (Exception error)
            {
                await StopMcpHostAsync();
                McpFailure("Configuration failed", error);
                if (enabled && wasRunning && !_mcpClosing)
                {
                    try { _mcpHost = await StartMcpAsync(previous, CancellationToken.None); }
                    catch (Exception restoreError) { McpFailure("Restore failed", restoreError); }
                }
                throw;
            }
        }
        finally
        {
            _mcpConfiguration.Release();
            McpStateChanged?.Invoke();
        }
    }

    private async Task StopMcpHostAsync()
    {
        if (_mcpHost is not { } host) return;
        _mcpHost = null;
        await host.DisposeAsync();
        AddLog("MCP", "Stopped", "The local MCP service stopped.");
    }

    private async Task ShutdownMcpAsync()
    {
        _mcpClosing = true;
        await _mcpConfiguration.WaitAsync();
        try { await StopMcpHostAsync(); }
        catch (Exception error) { McpFailure("Shutdown failed", error); }
        finally { _mcpConfiguration.Release(); }
    }

    private void McpFailure(string operation, Exception error)
    {
        McpError = operation;
        AddLog(new LogEntryItem(DateTimeOffset.UtcNow, "MCP", operation, "Check the port and local settings.", isError: true));
        _reporter?.Capture(error);
    }

    async Task<object> IMcpWorkspace.InvokeAsync(string tool, JsonObject args, CancellationToken cancellationToken)
    {
        var write = tool is "send_message" or "recall_message" or "simulate_event" or "simulate_request"
            or "create_user" or "create_group" or "switch_user";
        if (write) await _mcpMutations.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            Task<object>? operation = null;
            await RunOnUiAsync(() => operation = DispatchMcpAsync(tool, args, cancellationToken))
                .WaitAsync(cancellationToken).ConfigureAwait(false);
            return await operation!.ConfigureAwait(false);
        }
        finally { if (write) _mcpMutations.Release(); }
    }

    private async Task<object> DispatchMcpAsync(string tool, JsonObject args, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_disposed || _mcpClosing || !_initialized) throw new McpInputException("The workspace is unavailable.");
        try
        {
            var result = tool switch
            {
                "get_connection_status" or "list_protocols" or "get_logs" or "get_protocol_traffic"
                    or "wait_for_event" or "wait_for_message" => await InvokeMcpDiagnosticsAsync(tool, args, cancellationToken),
                "simulate_request" or "simulate_event" => await InvokeMcpSimulationAsync(tool, args, cancellationToken),
                _ => await InvokeMcpChatAsync(tool, args, cancellationToken),
            };
            AddLog("MCP", "Tool completed", tool);
            return result;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (McpInputException)
        {
            AddLog(new LogEntryItem(DateTimeOffset.UtcNow, "MCP", "Tool rejected", tool, isError: true));
            throw;
        }
        catch (Exception error)
        {
            AddLog(new LogEntryItem(DateTimeOffset.UtcNow, "MCP", "Tool failed", tool, isError: true));
            _reporter?.Capture(error);
            throw;
        }
    }
}
