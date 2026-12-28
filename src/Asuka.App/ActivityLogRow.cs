namespace Asuka.App;

/// <summary>Page-local selection state and sortable values for one activity entry.</summary>
public sealed class ActivityLogRow(LogEntryItem entry)
{
    public LogEntryItem Entry { get; } = entry;
    public long Timestamp => Entry.Timestamp.UtcTicks;
    public string TimeText => Entry.TimeText;
    public string Kind => Entry.Kind;
    public string Summary => Entry.Summary;
    public string Source => Entry.Protocol ?? "App";
    public string TypeLabel => Entry.IsError ? $"{Kind}, error" : Kind;
    public string PickLabel => $"Include in copy: {Entry.Header}";
    public bool IsPicked { get; set; }
}
