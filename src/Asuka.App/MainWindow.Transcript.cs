using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Asuka.App;

public sealed partial class MainWindow
{
    private ScrollViewer? _transcriptScroll;

    private void MessageList_Loaded(object sender, RoutedEventArgs args)
    {
        if (_closed) return;
        _transcriptScroll = FindMessageScrollViewer(MessageList);
    }

    private void ComposerPulseHost_SizeChanged(object sender, SizeChangedEventArgs args)
    {
        if (_closed || args.NewSize.Height <= 0) return;
        // The spacer travels with the history. Keep the last message clear even when a
        // reply, attachment or multiline draft expands the overlaid composer.
        var inset = Math.Ceiling(args.NewSize.Height + ComposerPulseHost.Margin.Bottom + 12);
        if (TranscriptTail.Height == inset) return;
        var atEnd = _transcriptScroll is { } scroll && scroll.ScrollableHeight - scroll.VerticalOffset < 1;
        TranscriptTail.Height = inset;
        EmptyChatState.Margin = new Thickness(0, 0, 0, inset);
        if (atEnd) ScrollTranscriptToEnd();
    }

    private void ScrollTranscriptToEnd()
    {
        MessageList.DispatcherQueue.TryEnqueue(() =>
        {
            if (_closed || MessageList.Items.Count == 0 || _transcriptScroll is not { } scroll) return;
            MessageList.UpdateLayout();
            _ = scroll.ChangeView(null, scroll.ScrollableHeight, null, disableAnimation: true);
        });
    }
}
