using Asuka.Core;
using Microsoft.UI.Xaml;

namespace Asuka.App;

/// <summary>Refresh an open dialog when its displayed whole-group mute expires.</summary>
internal sealed class GroupMuteExpiryTimer
{
    private readonly DispatcherTimer _timer = new();

    public GroupMuteExpiryTimer(Action refresh) => _timer.Tick += (_, _) => refresh();

    public void Schedule(Group? group)
    {
        _timer.Stop();
        if (group is not { WholeMuted: true, WholeMutedUntil: { } until }) return;
        var delay = until - DateTimeOffset.UtcNow;
        _timer.Interval = TimeSpan.FromMilliseconds(Math.Clamp(delay.TotalMilliseconds + 1, 1, int.MaxValue));
        _timer.Start();
    }

    public void Stop() => _timer.Stop();
}
