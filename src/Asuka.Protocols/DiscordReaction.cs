using System.Buffers;
using System.Globalization;
using System.Text;

namespace Asuka.Protocols;

/// <summary>A Discord reaction route value is a Unicode emoji or a custom name and snowflake.</summary>
public static class DiscordReaction
{
    public const string StorageType = "discord";
    private static readonly SearchValues<char> CustomNameCharacters = SearchValues.Create("abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789_");

    public static bool TryParse(string value, out string name, out string? id)
    {
        name = value;
        id = null;
        var colon = value.IndexOf(':');
        if (colon < 0) return IsUnicodeEmoji(value);
        var digits = value.AsSpan(colon + 1);
        if (colon is < 2 or > 32 || value.AsSpan(0, colon).ContainsAnyExcept(CustomNameCharacters)
            || digits.IsEmpty || digits[0] == '0' || digits.ContainsAnyExceptInRange('0', '9')
            || !ulong.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out _))
            return false;

        name = value[..colon];
        id = value[(colon + 1)..];
        return true;
    }

    private static bool IsUnicodeEmoji(string value)
    {
        if (value.Length == 0 || StringInfo.GetNextTextElementLength(value) != value.Length) return false;
        if (value[0] is '#' or '*' or >= '0' and <= '9')
            return value.AsSpan(1) is "\u20e3" or "\ufe0f\u20e3";
        if (!Rune.TryGetRuneAt(value, 0, out var first) || !IsEmojiScalar(first.Value)) return false;
        if (first.Value is >= 0x1F1E6 and <= 0x1F1FF)
            return value.Length == 4 && Rune.TryGetRuneAt(value, 2, out var second) && second.Value is >= 0x1F1E6 and <= 0x1F1FF;

        var text = value.AsSpan();
        if (first.Value == 0x1F3F4 && text.EndsWith("\U000e007f", StringComparison.Ordinal))
        {
            var tags = text[2..^2];
            foreach (var tag in tags.EnumerateRunes())
                if (tag.Value is < 0xE0020 or > 0xE007E) return false;
            return !tags.IsEmpty;
        }

        foreach (var range in text.Split('\u200d'))
        {
            var part = text[range];
            if (Rune.DecodeFromUtf16(part, out var scalar, out var length) != OperationStatus.Done || !IsEmojiScalar(scalar.Value))
                return false;
            var suffix = part[length..];
            if (suffix.StartsWith("\ufe0f", StringComparison.Ordinal)) suffix = suffix[1..];
            if (suffix.IsEmpty) continue;
            if (Rune.DecodeFromUtf16(suffix, out var modifier, out length) != OperationStatus.Done
                || modifier.Value is < 0x1F3FB or > 0x1F3FF || suffix.Length != length) return false;
        }
        return true;
    }

    // Non-ASCII ranges of the Emoji property from https://www.unicode.org/Public/17.0.0/ucd/emoji/emoji-data.txt
    // © 2025 Unicode, Inc. Unicode-3.0, https://www.unicode.org/license.txt
    private static bool IsEmojiScalar(int value) => value is
        0xA9 or 0xAE or 0x203C or 0x2049 or 0x2122 or 0x2139 or >= 0x2194 and <= 0x2199
        or >= 0x21A9 and <= 0x21AA or >= 0x231A and <= 0x231B or 0x2328 or 0x23CF or >= 0x23E9 and <= 0x23F3
        or >= 0x23F8 and <= 0x23FA or 0x24C2 or >= 0x25AA and <= 0x25AB or 0x25B6 or 0x25C0
        or >= 0x25FB and <= 0x25FE or >= 0x2600 and <= 0x2604 or 0x260E or 0x2611 or >= 0x2614 and <= 0x2615
        or 0x2618 or 0x261D or 0x2620 or >= 0x2622 and <= 0x2623 or 0x2626 or 0x262A or >= 0x262E and <= 0x262F
        or >= 0x2638 and <= 0x263A or 0x2640 or 0x2642 or >= 0x2648 and <= 0x2653 or >= 0x265F and <= 0x2660
        or 0x2663 or >= 0x2665 and <= 0x2666 or 0x2668 or 0x267B or >= 0x267E and <= 0x267F
        or >= 0x2692 and <= 0x2697 or 0x2699 or >= 0x269B and <= 0x269C or >= 0x26A0 and <= 0x26A1 or 0x26A7
        or >= 0x26AA and <= 0x26AB or >= 0x26B0 and <= 0x26B1 or >= 0x26BD and <= 0x26BE
        or >= 0x26C4 and <= 0x26C5 or 0x26C8 or >= 0x26CE and <= 0x26CF or 0x26D1 or >= 0x26D3 and <= 0x26D4
        or >= 0x26E9 and <= 0x26EA or >= 0x26F0 and <= 0x26F5 or >= 0x26F7 and <= 0x26FA or 0x26FD or 0x2702
        or 0x2705 or >= 0x2708 and <= 0x270D or 0x270F or 0x2712 or 0x2714 or 0x2716 or 0x271D or 0x2721
        or 0x2728 or >= 0x2733 and <= 0x2734 or 0x2744 or 0x2747 or 0x274C or 0x274E or >= 0x2753 and <= 0x2755
        or 0x2757 or >= 0x2763 and <= 0x2764 or >= 0x2795 and <= 0x2797 or 0x27A1 or 0x27B0 or 0x27BF
        or >= 0x2934 and <= 0x2935 or >= 0x2B05 and <= 0x2B07 or >= 0x2B1B and <= 0x2B1C or 0x2B50 or 0x2B55
        or 0x3030 or 0x303D or 0x3297 or 0x3299 or 0x1F004 or 0x1F0CF or >= 0x1F170 and <= 0x1F171
        or >= 0x1F17E and <= 0x1F17F or 0x1F18E or >= 0x1F191 and <= 0x1F19A or >= 0x1F1E6 and <= 0x1F1FF
        or >= 0x1F201 and <= 0x1F202 or 0x1F21A or 0x1F22F or >= 0x1F232 and <= 0x1F23A
        or >= 0x1F250 and <= 0x1F251 or >= 0x1F300 and <= 0x1F321 or >= 0x1F324 and <= 0x1F393
        or >= 0x1F396 and <= 0x1F397 or >= 0x1F399 and <= 0x1F39B or >= 0x1F39E and <= 0x1F3F0
        or >= 0x1F3F3 and <= 0x1F3F5 or >= 0x1F3F7 and <= 0x1F4FD or >= 0x1F4FF and <= 0x1F53D
        or >= 0x1F549 and <= 0x1F54E or >= 0x1F550 and <= 0x1F567 or >= 0x1F56F and <= 0x1F570
        or >= 0x1F573 and <= 0x1F57A or 0x1F587 or >= 0x1F58A and <= 0x1F58D or 0x1F590
        or >= 0x1F595 and <= 0x1F596 or >= 0x1F5A4 and <= 0x1F5A5 or 0x1F5A8 or >= 0x1F5B1 and <= 0x1F5B2
        or 0x1F5BC or >= 0x1F5C2 and <= 0x1F5C4 or >= 0x1F5D1 and <= 0x1F5D3 or >= 0x1F5DC and <= 0x1F5DE
        or 0x1F5E1 or 0x1F5E3 or 0x1F5E8 or 0x1F5EF or 0x1F5F3 or >= 0x1F5FA and <= 0x1F64F
        or >= 0x1F680 and <= 0x1F6C5 or >= 0x1F6CB and <= 0x1F6D2 or >= 0x1F6D5 and <= 0x1F6D8
        or >= 0x1F6DC and <= 0x1F6E5 or 0x1F6E9 or >= 0x1F6EB and <= 0x1F6EC or 0x1F6F0
        or >= 0x1F6F3 and <= 0x1F6FC or >= 0x1F7E0 and <= 0x1F7EB or 0x1F7F0 or >= 0x1F90C and <= 0x1F93A
        or >= 0x1F93C and <= 0x1F945 or >= 0x1F947 and <= 0x1F9FF or >= 0x1FA70 and <= 0x1FA7C
        or >= 0x1FA80 and <= 0x1FA8A or >= 0x1FA8E and <= 0x1FAC6 or 0x1FAC8 or >= 0x1FACD and <= 0x1FADC
        or >= 0x1FADF and <= 0x1FAEA or >= 0x1FAEF and <= 0x1FAF8;
}
