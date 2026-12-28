using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.ServerSentEvents;
using System.Text.Json.Nodes;
using Asuka.Mcp;
using ModelContextProtocol.Client;

namespace Asuka.Tests.Mcp;

[TestClass]
public sealed class McpHostTests
{
    private const string Token = "test-only-0123456789abcdef0123456789abcdef";
    private const string PrivateDetail = "private-workspace-failure-7263";
    private const string ReplyMarker = "workspace-reply-8351";

    [TestMethod]
    public async Task OfficialClientDiscoversToolsResourcesAndPrompt()
    {
        await using var host = await McpHost.StartAsync(0, Token, McpAccess.Admin, new FakeWorkspace());
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        await using var client = await McpClient.CreateAsync(new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = host.Endpoint,
            AdditionalHeaders = new Dictionary<string, string> { ["Authorization"] = "Bearer " + Token },
        }), cancellationToken: deadline.Token);
        Assert.HasCount(18, await client.ListToolsAsync(cancellationToken: deadline.Token));
        Assert.HasCount(2, await client.ListResourcesAsync(cancellationToken: deadline.Token));
        Assert.HasCount(1, await client.ListPromptsAsync(cancellationToken: deadline.Token));
        var result = await client.CallToolAsync("get_connection_status", cancellationToken: deadline.Token);
        Assert.IsFalse(result.IsError ?? false);
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("incorrect-0123456789abcdef0123456789abcdef")]
    public async Task InitializeRequiresValidBearerToken(string? token)
    {
        var workspace = new FakeWorkspace();
        await using var host = await McpHost.StartAsync(0, Token, McpAccess.Admin, workspace);
        using var client = CreateClient(host.Endpoint, token);
        using var response = await client.PostAsJsonAsync(host.Endpoint, InitializeRequest());
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.IsEmpty(workspace.Calls);
    }

    [TestMethod]
    public async Task InitializedSessionStillRequiresBearerTokenForToolCalls()
    {
        var workspace = new FakeWorkspace();
        await using var host = await McpHost.StartAsync(0, Token, McpAccess.ReadWrite, workspace);
        using var client = CreateClient(host.Endpoint);
        await InitializeAsync(client);
        client.DefaultRequestHeaders.Authorization = null;
        using var response = await client.PostAsJsonAsync(host.Endpoint, new
        {
            jsonrpc = "2.0",
            id = 2,
            method = "tools/call",
            @params = SendMessageParameters()
        });
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.IsEmpty(workspace.Calls);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task AuthenticatedInitializeRejectsOriginAndForeignHost(bool sendOrigin)
    {
        await using var host = await McpHost.StartAsync(0, Token, McpAccess.ReadOnly, new FakeWorkspace());
        using var client = CreateClient(host.Endpoint);
        if (sendOrigin)
        {
            client.DefaultRequestHeaders.Add("Origin", host.Endpoint.GetLeftPart(UriPartial.Authority));
        }
        else
        {
            client.DefaultRequestHeaders.Host = $"example.invalid:{host.Endpoint.Port}";
        }

        using var response = await client.PostAsJsonAsync(host.Endpoint, InitializeRequest());
        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [TestMethod]
    [DataRow(McpAccess.ReadOnly)]
    [DataRow(McpAccess.ReadWrite)]
    [DataRow(McpAccess.Admin)]
    public async Task DiscoveryExposesExactlyTheAllowedTools(McpAccess access)
    {
        var workspace = new FakeWorkspace();
        await using var host = await McpHost.StartAsync(0, Token, access, workspace);
        using var client = CreateClient(host.Endpoint);
        await InitializeAsync(client);
        var reply = await RpcAsync(client, 2, "tools/list", new { });
        var names = reply["result"]!["tools"]!.AsArray()
            .Select(tool => tool!["name"]!.GetValue<string>()).ToArray();
        List<string> expected =
        [
            "list_users", "get_messages", "list_groups", "list_conversations", "get_members",
            "get_connection_status", "list_protocols", "get_logs", "get_protocol_traffic",
            "wait_for_message", "wait_for_event"
        ];
        if (access is McpAccess.ReadWrite or McpAccess.Admin)
        {
            expected.AddRange(["send_message", "recall_message", "simulate_event", "simulate_request"]);
        }
        if (access == McpAccess.Admin)
        {
            expected.AddRange(["create_user", "switch_user", "create_group"]);
        }

        CollectionAssert.AreEquivalent(expected, names);
        Assert.IsEmpty(workspace.Calls);
    }

    [TestMethod]
    public async Task ReadOnlyCannotCallSendMessageDirectly()
    {
        var workspace = new FakeWorkspace();
        await using var host = await McpHost.StartAsync(0, Token, McpAccess.ReadOnly, workspace);
        using var client = CreateClient(host.Endpoint);
        await InitializeAsync(client);
        var reply = await SendMessageAsync(client);
        AssertToolFailure(reply);
        Assert.IsEmpty(workspace.Calls);
    }

    [TestMethod]
    public async Task ReadWriteCannotInvokeAdminToolsAndInvalidLimitsNeverDispatch()
    {
        var workspace = new FakeWorkspace();
        await using var host = await McpHost.StartAsync(0, Token, McpAccess.ReadWrite, workspace);
        using var client = CreateClient(host.Endpoint);
        await InitializeAsync(client);
        AssertToolFailure(await RpcAsync(client, 2, "tools/call",
            new { name = "create_group", arguments = new { id = "17", name = "Group" } }));
        AssertToolFailure(await RpcAsync(client, 3, "tools/call",
            new { name = "get_messages", arguments = new { limit = 101 } }));
        AssertToolFailure(await RpcAsync(client, 4, "tools/call",
            new { name = "wait_for_event", arguments = new { timeoutSeconds = 0 } }));
        Assert.IsEmpty(workspace.Calls);
    }

    [TestMethod]
    public async Task StoppingServerCancelsWaitingToolAndReleasesPort()
    {
        var workspace = new WaitingWorkspace();
        await using var host = await McpHost.StartAsync(0, Token, McpAccess.ReadOnly, workspace);
        using var client = CreateClient(host.Endpoint);
        await InitializeAsync(client);
        var request = client.PostAsJsonAsync(host.Endpoint, new
        {
            jsonrpc = "2.0",
            id = 2,
            method = "tools/call",
            @params = new { name = "wait_for_event", arguments = new { timeoutSeconds = 55 } },
        });
        await workspace.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await host.DisposeAsync();
        await workspace.Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(2));
        try { using var response = await request; }
        catch (HttpRequestException) { /* The server may close the response before flushing. */ }
        await using var replacement = await McpHost.StartAsync(host.Endpoint.Port, Token, McpAccess.ReadOnly, workspace);
        Assert.AreEqual(host.Endpoint, replacement.Endpoint);
    }

    private sealed class WaitingWorkspace : IMcpWorkspace
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Cancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<object> InvokeAsync(string tool, JsonObject args, CancellationToken cancellationToken)
        {
            Started.TrySetResult();
            using var registration = cancellationToken.Register(() => Cancelled.TrySetResult());
            await Task.Delay(TimeSpan.FromSeconds(10), cancellationToken);
            return new { };
        }
    }

    [TestMethod]
    public async Task SendMessageRoundTripsTextAndOmitsAbsentChatId()
    {
        var workspace = new FakeWorkspace();
        await using var host = await McpHost.StartAsync(0, Token, McpAccess.ReadWrite, workspace);
        using var client = CreateClient(host.Endpoint);
        await InitializeAsync(client);
        var reply = await SendMessageAsync(client);
        var call = workspace.Calls.Single();
        Assert.AreEqual("send_message", call.Tool);
        Assert.IsTrue(JsonNode.DeepEquals(new JsonObject { ["text"] = "Hello, 世界!" }, call.Args));
        var result = reply["result"]!.AsObject();
        Assert.IsFalse((bool?)result["isError"] ?? false);
        StringAssert.Contains(result["content"]!.ToJsonString(), ReplyMarker);
    }

    [TestMethod]
    public async Task UnexpectedWorkspaceExceptionDoesNotExposeInternalDetails()
    {
        var workspace = new FakeWorkspace { Fail = true };
        await using var host = await McpHost.StartAsync(0, Token, McpAccess.ReadWrite, workspace);
        using var client = CreateClient(host.Endpoint);
        await InitializeAsync(client);
        var reply = await SendMessageAsync(client);
        Assert.AreEqual("send_message", workspace.Calls.Single().Tool);
        AssertToolFailure(reply);
        var body = reply.ToJsonString();
        Assert.DoesNotContain(PrivateDetail, body);
        Assert.DoesNotContain(Token, body);
        Assert.DoesNotContain(nameof(InvalidOperationException), body);
    }

    [TestMethod]
    public async Task DisposalAllowsImmediateRestartOnSameLoopbackPort()
    {
        Uri endpoint;
        await using (var host = await McpHost.StartAsync(0, Token, McpAccess.ReadOnly, new FakeWorkspace()))
        {
            endpoint = host.Endpoint;
            Assert.IsGreaterThan(0, endpoint.Port);
            Assert.AreEqual(new Uri($"http://127.0.0.1:{endpoint.Port}/mcp"), endpoint);
            using var client = CreateClient(endpoint);
            await InitializeAsync(client);
        }

        await using var restarted = await McpHost.StartAsync(endpoint.Port, Token, McpAccess.ReadOnly, new FakeWorkspace());
        Assert.AreEqual(endpoint, restarted.Endpoint);
        using var secondClient = CreateClient(endpoint);
        await InitializeAsync(secondClient);
    }

    private static HttpClient CreateClient(Uri endpoint, string? token = Token)
    {
        var client = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false })
        {
            BaseAddress = endpoint,
            Timeout = TimeSpan.FromSeconds(10)
        };
        client.DefaultRequestHeaders.Accept.ParseAdd("application/json, text/event-stream");
        if (token is not null)
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }
        return client;
    }

    private static object InitializeRequest() => new
    {
        jsonrpc = "2.0",
        id = 1,
        method = "initialize",
        @params = new
        {
            protocolVersion = "2025-11-25",
            capabilities = new { },
            clientInfo = new { name = "Asuka.Tests", version = "1.0" }
        }
    };

    private static async Task InitializeAsync(HttpClient client)
    {
        using var response = await client.PostAsJsonAsync(client.BaseAddress, InitializeRequest());
        var reply = await ReadReplyAsync(response, 1);
        var version = reply["result"]!["protocolVersion"]!.GetValue<string>();
        client.DefaultRequestHeaders.Add("MCP-Protocol-Version", version);
        if (response.Headers.TryGetValues("Mcp-Session-Id", out var session))
        {
            client.DefaultRequestHeaders.Add("Mcp-Session-Id", session.Single());
        }

        using var initialized = await client.PostAsJsonAsync(client.BaseAddress,
            new { jsonrpc = "2.0", method = "notifications/initialized" });
        initialized.EnsureSuccessStatusCode();
    }

    private static object SendMessageParameters() =>
        new { name = "send_message", arguments = new { text = "Hello, 世界!" } };

    private static Task<JsonObject> SendMessageAsync(HttpClient client) =>
        RpcAsync(client, 2, "tools/call", SendMessageParameters());

    private static void AssertToolFailure(JsonObject reply) =>
        Assert.IsTrue(reply["error"] is JsonObject || (bool?)reply["result"]?["isError"] == true);

    private static async Task<JsonObject> RpcAsync(HttpClient client, int id, string method, object parameters)
    {
        using var response = await client.PostAsJsonAsync(client.BaseAddress,
            new { jsonrpc = "2.0", id, method, @params = parameters });
        return await ReadReplyAsync(response, id);
    }

    private static async Task<JsonObject> ReadReplyAsync(HttpResponseMessage response, int id)
    {
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentType?.MediaType == "text/event-stream")
        {
            await using var stream = await response.Content.ReadAsStreamAsync();
            await foreach (var item in SseParser.Create(stream).EnumerateAsync())
            {
                if (string.IsNullOrWhiteSpace(item.Data)) continue;
                var message = JsonNode.Parse(item.Data)!.AsObject();
                if ((int?)message["id"] == id) return message;
            }
            throw new AssertFailedException($"No SSE reply for JSON-RPC request {id}.");
        }

        var reply = await response.Content.ReadFromJsonAsync<JsonObject>();
        Assert.IsNotNull(reply);
        Assert.AreEqual(id, (int)reply["id"]!);
        return reply;
    }

    private sealed class FakeWorkspace : IMcpWorkspace
    {
        public ConcurrentQueue<(string Tool, JsonObject Args)> Calls { get; } = new();
        public bool Fail { get; init; }

        public Task<object> InvokeAsync(string tool, JsonObject args, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Calls.Enqueue((tool, args.DeepClone().AsObject()));
            return Fail
                ? Task.FromException<object>(new InvalidOperationException($"{PrivateDetail} {Token}"))
                : Task.FromResult<object>(new { messageId = ReplyMarker });
        }
    }
}
