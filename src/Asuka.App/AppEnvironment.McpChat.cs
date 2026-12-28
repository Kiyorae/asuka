using System.Text.Json.Nodes;
using JsonValue = System.Text.Json.Nodes.JsonValue;
using Asuka.Core;
using Asuka.Mcp;

namespace Asuka.App;

public sealed partial class AppEnvironment
{
    private async Task<object> InvokeMcpChatAsync(string tool, JsonObject args, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var limit = 50;
        if (args["limit"] is { } supplied && (supplied is not JsonValue number
            || !number.TryGetValue(out limit) || limit is < 1 or > 100))
            throw new McpInputException("Limit must be between 1 and 100.");

        string Required(string key)
        {
            if (args[key] is not JsonValue value || !value.TryGetValue<string>(out var text)
                || string.IsNullOrWhiteSpace(text))
                throw new McpInputException("A required text argument is missing or empty.");
            return text.Trim();
        }

        string NewId()
        {
            var id = Required("id");
            if (id.Length > 64 || id.Contains(':') || id.Any(char.IsControl))
                throw new McpInputException("Invalid user or group ID.");
            return id;
        }

        static string Clip(string value, int max = 128) =>
            value.Length <= max ? value : value[..(char.IsHighSurrogate(value[max - 1]) ? max - 1 : max)] + "…";

        bool Available(Chat chat) => chat.SelfId == BotPersona?.Id
            && IsChatCompatible(chat, CurrentPersona, BotPersona);

        Chat ResolveChat()
        {
            var chat = SelectedChat;
            if (args.ContainsKey("chatId"))
            {
                var id = Required("chatId");
                if (chat?.Id != id)
                    chat = Conversations.FirstOrDefault(item => item.Chat.Id == id)?.Chat;
            }
            if (chat is null || !Available(chat))
                throw new McpInputException("Choose an available conversation from list_conversations.");
            return chat;
        }

        switch (tool)
        {
            case "list_users":
                return Personas.Take(limit).Select(item => new
                {
                    userId = item.Id,
                    name = Clip(item.User.Name),
                    displayName = Clip(item.DisplayName),
                    isCurrent = item.Id == CurrentPersona?.Id,
                    isBot = item.Id == BotPersona?.Id
                }).ToArray();

            case "list_groups":
                return Groups.Take(limit).Select(group => new
                {
                    groupId = group.Id,
                    name = Clip(group.Name),
                    chatId = BotPersona is { } bot ? new Chat(ChatScene.Group, group.Id, bot.Id).Id : null
                }).ToArray();

            case "list_conversations":
                return Conversations.Where(item => Available(item.Chat)).Take(limit).Select(item => new
                {
                    chatId = item.Chat.Id,
                    title = Clip(item.Title),
                    scene = item.Chat.Scene.ToString().ToLowerInvariant(),
                    peerId = item.Chat.PeerId,
                    isSelected = item.Chat == SelectedChat
                }).ToArray();

            case "get_members":
                {
                    var groupId = Required("groupId");
                    if (await Store.GetGroupAsync(groupId, cancellationToken) is null)
                        throw new McpInputException("Group not found.");
                    var roster = await GetRosterAsync(groupId, cancellationToken);
                    return roster.Take(limit).Select(item => new
                    {
                        userId = item.User.Id,
                        name = Clip(item.User.DisplayName),
                        card = Clip(item.Member.Card),
                        role = item.Member.Role.ToString(),
                        isMuted = item.Member.IsMuted
                    }).ToArray();
                }

            case "get_messages":
                {
                    var chat = ResolveChat();
                    var messages = await Store.GetMessagesAsync(chat, limit, cancellationToken);
                    if (!Available(chat))
                        throw new McpInputException("The conversation is no longer available.");
                    return new
                    {
                        chatId = chat.Id,
                        messages = messages.Select(message => new
                        {
                            messageId = message.Id,
                            time = message.Time,
                            senderId = message.Anonymous is null ? message.SenderId : null,
                            isAnonymous = message.Anonymous is not null,
                            isRecalled = message.IsRecalled,
                            text = message.IsRecalled ? null : Clip(message.Content.TextPreview(), 1024)
                        }).ToArray()
                    };
                }

            case "send_message":
                {
                    var chat = ResolveChat();
                    var text = Required("text");
                    if (!HasReadyMessageContext || (CurrentPersona?.Id == BotPersona?.Id && !IsBotOnline))
                        throw new McpInputException("A ready messaging session is required.");

                    // Explicit destinations must not change the UI selection or draft.
                    var sent = chat == SelectedChat
                        ? await SendAsync(text, [], cancellationToken)
                        : await Platform.SendMessageAsync(chat.Scene, chat.PeerId, CurrentPersona!.Id, chat.SelfId,
                            [MessageSegment.FromText(text)], cancellationToken);
                    return new { chatId = sent.Chat.Id, messageId = sent.Id, senderId = sent.SenderId };
                }

            case "recall_message":
                {
                    var id = Required("messageId");
                    var actorId = CurrentPersona?.Id;
                    var message = await Store.GetMessageAsync(id, cancellationToken);
                    if (message is null || !Available(message.Chat) || actorId != CurrentPersona?.Id)
                        throw new McpInputException("Message unavailable for the active identity.");
                    await RecallMessageAsync(id, cancellationToken);
                    return new { chatId = message.Chat.Id, messageId = id, recalled = true };
                }

            case "create_user":
                {
                    var user = new User(Required("name"), id: NewId());
                    // SaveUserAsync also updates existing users.
                    if (await Store.GetUserAsync(user.Id, cancellationToken) is not null)
                        throw new McpInputException("User ID already exists.");
                    await Platform.SaveUserAsync(user, cancellationToken);
                    await RefreshAllAsync(cancellationToken);
                    return new { userId = user.Id, name = Clip(user.Name) };
                }

            case "switch_user":
                {
                    var id = Required("userId");
                    if (await Store.GetUserAsync(id, cancellationToken) is null)
                        throw new McpInputException("User not found.");
                    if (CurrentPersona?.Id != id)
                        await ApplyPreferencesAsync(Preferences with { ActiveUserId = id }, cancellationToken);
                    return new { userId = CurrentPersona?.Id, botId = BotPersona?.Id };
                }

            case "create_group":
                {
                    if (CurrentPersona is not { } owner || BotPersona is not { } bot)
                        throw new McpInputException("Select a sending identity and bot account first.");
                    var group = new Group(Required("name"), id: NewId());
                    if (await Store.GetGroupAsync(group.Id, cancellationToken) is not null)
                        throw new McpInputException("Group ID already exists.");
                    if (CurrentPersona?.Id != owner.Id || BotPersona?.Id != bot.Id)
                        throw new McpInputException("The active identity or bot changed.");

                    // Mirror CreateGroupAsync with the supplied ID and leave the selected chat alone.
                    await Platform.CreateGroupAsync(group, owner.Id, cancellationToken);
                    if (owner.Id != bot.Id)
                        await Platform.AddMemberAsync(group.Id, bot.Id, owner.Id,
                            GroupMemberChangeReason.Administrative, cancellationToken);
                    await RefreshAllAsync(cancellationToken);
                    return new
                    {
                        groupId = group.Id,
                        name = Clip(group.Name),
                        ownerId = owner.Id,
                        chatId = new Chat(ChatScene.Group, group.Id, bot.Id).Id
                    };
                }

            default:
                throw new McpInputException("Unknown chat tool.");
        }
    }
}
