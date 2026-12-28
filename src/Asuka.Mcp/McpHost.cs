using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.AspNetCore;
using ModelContextProtocol.Protocol;

namespace Asuka.Mcp;

public enum McpAccess { ReadOnly, ReadWrite, Admin }

public interface IMcpWorkspace
{
    Task<object> InvokeAsync(string tool, JsonObject args, CancellationToken cancellationToken);
}

/// <summary>A validation message safe to return to a caller, without original data or exception text.</summary>
public sealed class McpInputException(string message) : Exception(message);

public sealed class McpHost : IAsyncDisposable
{
    private readonly WebApplication _app;
    private int _stopped;

    private McpHost(WebApplication app)
    {
        _app = app;
        Endpoint = new Uri(new Uri(app.Urls.Single()), "/mcp");
    }

    public Uri Endpoint { get; }

    public static async Task<McpHost> StartAsync(int port, string token, McpAccess access, IMcpWorkspace workspace,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        if (port is < 0 or > 65535) throw new ArgumentOutOfRangeException(nameof(port));
        if (!Enum.IsDefined(access)) throw new ArgumentOutOfRangeException(nameof(access));
        if (string.IsNullOrWhiteSpace(token) || token.Length < 32 || token.Any(char.IsWhiteSpace))
            throw new ArgumentException("A separate MCP bearer token is required.", nameof(token));

        var expected = Encoding.UTF8.GetBytes(token);
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
        {
            ApplicationName = typeof(McpHost).Assembly.GetName().Name,
            ContentRootPath = AppContext.BaseDirectory,
            EnvironmentName = Environments.Production,
            Args = [],
        });
        // Never inherit hosting URLs, launch profiles or debug console logging from a parent process.
        builder.Configuration.Sources.Clear();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options =>
        {
            options.Listen(IPAddress.Loopback, port);
            options.AddServerHeader = false;
            options.Limits.MaxRequestBodySize = 256 * 1024;
            options.Limits.MaxConcurrentConnections = 64;
        });
        builder.Services.Configure<HostOptions>(options => options.ShutdownTimeout = TimeSpan.FromSeconds(5));
        builder.Services.AddSingleton(workspace);
        var server = builder.Services.AddMcpServer(options =>
        {
            options.ServerInfo = new Implementation
            {
                Name = "asuka",
                Version = typeof(McpHost).Assembly.GetName().Version!.ToString(),
            };
        }).WithHttpTransport(options => options.SessionMode = HttpServerSessionMode.Stateless)
            .WithTools<ReadTools>()
            .WithResources<WorkspaceResources>()
            .WithPrompts<WorkspacePrompts>();
        // Register only the permitted methods. An undiscoverable tool is also uncallable.
        if (access >= McpAccess.ReadWrite) server.WithTools<WriteTools>();
        if (access == McpAccess.Admin) server.WithTools<AdminTools>();

        var app = builder.Build();
        try
        {
            app.Use(async (context, next) =>
            {
                var request = context.Request;
                if (request.Headers.ContainsKey("Origin") || request.Host.Host is not ("127.0.0.1" or "localhost")
                    || request.Host.Port is int requested && requested != context.Connection.LocalPort)
                {
                    context.Response.StatusCode = StatusCodes.Status403Forbidden;
                    return;
                }
                var authorization = request.Headers.Authorization.ToString();
                if (!authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
                    || !CryptographicOperations.FixedTimeEquals(expected, Encoding.UTF8.GetBytes(authorization[7..])))
                {
                    context.Response.Headers.WWWAuthenticate = "Bearer";
                    context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                    return;
                }
                context.Response.Headers.CacheControl = "no-store";
                using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(
                    context.RequestAborted, app.Lifetime.ApplicationStopping);
                context.RequestAborted = lifetime.Token;
                await next(context).ConfigureAwait(false);
            });
            app.MapMcp("/mcp");
            await app.StartAsync(cancellationToken).ConfigureAwait(false);
            return new McpHost(app);
        }
        catch
        {
            await app.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _stopped, 1) != 0) return;
        try { await _app.StopAsync().ConfigureAwait(false); }
        finally { await _app.DisposeAsync().ConfigureAwait(false); }
    }
}
