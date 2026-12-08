using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;

namespace Asuka.Protocols;

internal sealed record DiscordAllowedMentions(bool Everyone, bool AllUsers, HashSet<string> Users, bool RepliedUser)
{
    internal bool AllowsUser(string id) => AllUsers || Users.Contains(id);

    internal static DiscordAllowedMentions Parse(JsonNode? node)
    {
        if (node is null) return new(true, true, [], false);
        if (node is not JsonObject policy) throw new BadHttpRequestException("Expected an allowed_mentions object");
        var types = new HashSet<string>(StringComparer.Ordinal);
        foreach (var type in ReadArray(policy, "parse"))
        {
            var name = type?.ToString();
            if (name is not ("everyone" or "users" or "roles"))
                throw new BadHttpRequestException("Invalid allowed mention type");
            types.Add(name);
        }
        var users = ReadIds(policy, "users", types);
        // Simulated guilds expose no mentionable roles. Validate role policies and retain role tags as text.
        ReadIds(policy, "roles", types);
        return new(types.Contains("everyone"), types.Contains("users"), users, DiscordBotProtocol.OptionalBoolean(policy, "replied_user"));
    }

    private static JsonArray ReadArray(JsonObject policy, string key) => policy[key] switch
    {
        null => [],
        JsonArray items => items,
        _ => throw new BadHttpRequestException($"Expected an array for {key}"),
    };

    private static HashSet<string> ReadIds(JsonObject policy, string key, HashSet<string> types)
    {
        var items = ReadArray(policy, key);
        if (items.Count > 100 || items.Count > 0 && types.Contains(key))
            throw new BadHttpRequestException($"Invalid allowed mention list for {key}");
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in items)
        {
            if (item?.GetValueKind() is not (JsonValueKind.String or JsonValueKind.Number)
                || !ulong.TryParse(item.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id == 0)
                throw new BadHttpRequestException($"Expected a snowflake in {key}");
            ids.Add(id.ToString(CultureInfo.InvariantCulture));
        }
        return ids;
    }
}
