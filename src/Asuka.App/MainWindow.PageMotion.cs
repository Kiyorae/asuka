using System.Numerics;
using Microsoft.UI.Xaml;

namespace Asuka.App;

public sealed partial class MainWindow
{
    private CancellationTokenSource? _paneDetailsCancellation;

    private Task FadeOutPageAsync(FrameworkElement page, CancellationToken token) =>
        FluentMotion.FadeAsync(false, TimeSpan.FromMilliseconds(70), token, page, PageHeaderContent);

    private Task EnterPageAsync(FrameworkElement page, int direction, CancellationToken token)
    {
        // Returning to the outgoing page needs only a reversal of its fade.
        if (direction == 0)
        {
            return FluentMotion.FadeAsync(true, TimeSpan.FromMilliseconds(120), token, page, PageHeaderContent);
        }

        return Task.WhenAll(
            FluentMotion.FadeAsync(true, TimeSpan.FromMilliseconds(140), token, PageHeaderContent),
            FluentMotion.EnterAsync(page, new Vector3(12 * direction, 0, 0),
                TimeSpan.FromMilliseconds(180), cancellationToken: token));
    }

    private async Task SetPaneDetailsAsync(bool visible)
    {
        var token = RestartMotion(ref _paneDetailsCancellation);
        // NavigationView owns the slide. Keep the expanded layout until the labels fade out.
        if (visible) SetPaneDetailsLayout(true);

        var duration = _loaded ? TimeSpan.FromMilliseconds(visible ? 150 : 80) : TimeSpan.Zero;
        await FluentMotion.FadeAsync(visible, duration, token,
            ConnectionDetailsPanel, ProfileDetailsPanel, ProfileChevron);

        if (!_closed && !token.IsCancellationRequested && !visible)
        {
            SetPaneDetailsLayout(false);
        }
    }

    private void SetPaneDetailsLayout(bool visible)
    {
        var visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        ConnectionDetailsPanel.Visibility = visibility;
        ProfileDetailsPanel.Visibility = visibility;
        ProfileChevron.Visibility = visibility;
        ProfileButton.HorizontalAlignment = visible ? HorizontalAlignment.Stretch : HorizontalAlignment.Left;
        ProfileButton.Width = visible ? double.NaN : 40;
    }
}
