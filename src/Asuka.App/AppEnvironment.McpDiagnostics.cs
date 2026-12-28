using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Text.Json.Nodes;
using Asuka.Core;
using Asuka.Mcp;
using Asuka.Protocols;

namespace Asuka.App;

public sealed partial class AppEnvironment
{
    private async Task<object> InvokeMcpDiagnosticsAsync(string tool, JsonObject args, CancellationToken token)
    {
        var limit = args["limit"]?.GetValue<int>() ?? 50;
        var errorsOnly = args["errorsOnly"]?.GetValue<bool>() == true;
        switch (tool)
        {
            case "get_connection_status":
                return new
                {
                    protocol = Preferences.Protocol.DisplayName(),
                    transport = Preferences.Protocol.SelectTransport(Preferences.Transport).ToString(),
                    state = _session?.State.Kind.ToString() ?? "Idle",
                    demo = IsShowcaseMode,
                    botId = BotPersona?.Id,
                    userId = CurrentPersona?.Id,
                    chatId = SelectedChat?.Id,
                    online = IsBotOnline,
                    canCompose = CanCompose,
                };
            case "list_protocols":
                return Enum.GetValues<ProtocolKind>().Select(kind =>
                {
                    var capabilities = ProtocolCapabilities.For(kind);
                    return new
                    {
                        name = kind.DisplayName(),
                        active = Preferences.Protocol == kind,
                        transports = Enum.GetValues<TransportMode>().Where(mode => kind.SelectTransport(mode) == mode)
                            .Select(mode => mode.ToString()).ToArray(),
                        capabilities.Reactions,
                        capabilities.GroupNudgeEvents,
                        capabilities.GroupHonors,
                        requests = Enum.GetValues<RequestKind>().Where(capabilities.SupportsRequest)
                            .Select(request => System.Text.Json.JsonNamingPolicy.CamelCase.ConvertName(request.ToString())).ToArray(),
                    };
                }).ToArray();
            case "get_logs":
                return Recent(Logs, limit, errorsOnly)
                    .Select(item => new
                    {
                        item.Timestamp,
                        item.Category,
                        item.Summary,
                        item.IsError,
                        tool = item.Category == "MCP" && item.Summary.StartsWith("Tool ", StringComparison.Ordinal)
                            ? item.Detail : null,
                    }).ToArray();
            case "get_protocol_traffic":
                return Recent(RawTraffic, limit, errorsOnly).Select(TrafficMetadata).ToArray();
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(args["timeoutSeconds"]!.GetValue<int>()));
        try
        {
            return tool == "wait_for_event"
                ? await WaitForMcpEventAsync(args, timeout.Token)
                : await WaitForMcpMessageAsync(args, timeout.Token);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested && !token.IsCancellationRequested)
        {
            return new { timedOut = true };
        }
    }

    private static Stack<LogEntryItem> Recent(ObservableCollection<LogEntryItem> source, int limit, bool errorsOnly)
    {
        var recent = new Stack<LogEntryItem>(limit);
        for (var index = source.Count - 1; index >= 0 && recent.Count < limit; index--)
            if (!errorsOnly || source[index].IsError) recent.Push(source[index]);
        return recent;
    }

    // Summaries can include request paths or caller-provided action names.
    private static object TrafficMetadata(LogEntryItem item) => new
    {
        item.EventId,
        item.Timestamp,
        item.Protocol,
        direction = item.Direction?.ToString(),
        item.IsError,
        item.ResponseCode,
        failure = item.IsError ? item.FailureKind.ToString() : null,
    };

    private async Task<object> WaitForMcpEventAsync(JsonObject args, CancellationToken token)
    {
        var direction = args["direction"]?.GetValue<string>();
        if (direction is not null && !Enum.GetNames<TrafficDirection>().Contains(direction, StringComparer.OrdinalIgnoreCase))
            throw new McpInputException("Use InboundCall, OutboundEvent or Reply.");
        bool Matches(LogEntryItem entry) => direction is null ||
            string.Equals(entry.Direction?.ToString(), direction, StringComparison.OrdinalIgnoreCase);

        if (args["afterEventId"]?.GetValue<string>() is { } cursor)
        {
            if (!Guid.TryParse(cursor, out var id) || RawTraffic.FirstOrDefault(item => item.EventId == id) is not { } anchor)
                throw new McpInputException("Unknown event cursor. Read get_protocol_traffic again.");
            var existing = RawTraffic.Skip(RawTraffic.IndexOf(anchor) + 1).FirstOrDefault(Matches);
            if (existing is not null) return TrafficMetadata(existing);
        }

        var source = new TaskCompletionSource<LogEntryItem>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Observe(object? sender, NotifyCollectionChangedEventArgs change)
        {
            if (change.NewItems is null) return;
            foreach (LogEntryItem entry in change.NewItems)
                if (Matches(entry)) source.TrySetResult(entry);
        }
        RawTraffic.CollectionChanged += Observe;
        try { return TrafficMetadata(await source.Task.WaitAsync(token)); }
        finally { RawTraffic.CollectionChanged -= Observe; }
    }

    private async Task<object> WaitForMcpMessageAsync(JsonObject args, CancellationToken token)
    {
        var id = args["chatId"]?.GetValue<string>() ?? SelectedChat?.Id;
        var chat = id == SelectedChat?.Id ? SelectedChat : Conversations.FirstOrDefault(c => c.Id == id)?.Chat;
        var actor = CurrentPersona?.Id;
        if (chat is null || chat.SelfId != BotPersona?.Id || !IsChatCompatible(chat, CurrentPersona, BotPersona))
            throw new McpInputException("Choose an available conversation from list_conversations.");
        var sender = args["senderId"]?.GetValue<string>();
        var contains = args["contains"]?.GetValue<string>();
        long? sequence = null;
        if (args["afterMessageId"]?.GetValue<string>() is { } cursor)
        {
            var anchor = await Store.GetMessageAsync(cursor, token);
            if (anchor is null || anchor.Chat != chat) throw new McpInputException("Unknown message cursor for this conversation.");
            sequence = anchor.Seq;
        }

        await foreach (var messages in Store.ObserveMessagesAsync(chat, 200, token))
        {
            if (CurrentPersona?.Id != actor || BotPersona?.Id != chat.SelfId)
                throw new McpInputException("The workspace identity changed.");
            sequence ??= messages.Count == 0 ? 0 : messages[^1].Seq;
            foreach (var message in messages)
            {
                if (message.Seq <= sequence || message.IsRecalled) continue;
                sequence = message.Seq;
                var senderId = message.Anonymous is null ? message.SenderId : null;
                if (sender is not null && sender != senderId) continue;
                var text = message.Content.TextPreview();
                if (contains is not null && !text.Contains(contains, StringComparison.OrdinalIgnoreCase)) continue;
                return new
                {
                    chatId = chat.Id,
                    messageId = message.Id,
                    senderId,
                    message.Time,
                    text = text.Length <= 1024 ? text : text[..1024],
                };
            }
        }
        throw new McpInputException("Workspace closed.");
    }
}
