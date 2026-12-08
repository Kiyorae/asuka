using System.Text.Json.Nodes;

namespace Asuka.Protocols;

// Callers hold Gate through lookup, creation and registration. MESSAGE_CREATE can reach
// the event pump before SendMessageAsync returns, so encoding also observes this gate.
internal sealed class DiscordMessageNonces(TimeProvider clock, int capacity = 1024)
{
    private sealed record Entry(string Author, string Key, JsonNode Nonce, string MessageId, long Timestamp);
    private readonly Queue<Entry> _entries = new();
    internal SemaphoreSlim Gate { get; } = new(1, 1);

    internal string? FindMessage(string author, JsonNode nonce)
    {
        Prune();
        var key = nonce.ToString();
        return _entries.LastOrDefault(entry => entry.Author == author && entry.Key == key)?.MessageId;
    }

    internal JsonNode? FindNonce(string messageId)
    {
        Prune();
        return _entries.FirstOrDefault(entry => entry.MessageId == messageId)?.Nonce.DeepClone();
    }

    internal void Record(string author, JsonNode nonce, string messageId)
    {
        Prune();
        if (_entries.Count == capacity) _entries.Dequeue();
        _entries.Enqueue(new Entry(author, nonce.ToString(), nonce.DeepClone(), messageId, clock.GetTimestamp()));
    }

    private void Prune()
    {
        while (_entries.TryPeek(out var oldest) && clock.GetElapsedTime(oldest.Timestamp) >= TimeSpan.FromMinutes(5))
            _entries.Dequeue();
    }
}
