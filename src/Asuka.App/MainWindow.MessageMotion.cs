using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Asuka.App;

public sealed partial class MainWindow
{
    private (string? Chat, string? Persona) _messageMotionContext;
    private string? _messageMotionTail;

    private void AnimateNewMessages(List<ListViewItem> newContainers)
    {
        // Advance even on silent refreshes so hidden or reduced-motion updates never queue up.
        var context = (_environment.SelectedChat?.Id, _environment.CurrentPersona?.Id);
        var sameContext = context == _messageMotionContext;
        var previousTail = _messageMotionTail;
        _messageMotionContext = context;
        _messageMotionTail = _environment.Messages.LastOrDefault()?.Id;

        if (!sameContext || _environment.SelectedChat is null || newContainers.Count == 0
            || !FluentMotion.AreAnimationsEnabled)
        {
            return;
        }

        // A history replacement or prepend can also introduce unseen IDs.
        var tailIndex = -1;
        if (previousTail is not null)
        {
            if (!_messageRows.TryGetValue(previousTail, out var tail)) return;
            tailIndex = MessageList.Items.IndexOf(tail.Container);
            if (tailIndex < 0) return;
        }

        var arrivals = newContainers.TakeLast(4)
            .Where(row => MessageList.Items.IndexOf(row) > tailIndex)
            .ToArray();
        for (var index = 0; index < arrivals.Length; index++)
        {
            if (arrivals[index].Content is FrameworkElement content)
            {
                AnimateMessageContent(content, TimeSpan.FromMilliseconds(index * 24));
            }
        }
    }

    private static void AnimateMessageContent(FrameworkElement content, TimeSpan delay)
    {
        // Animate the bubble and byline together, leaving list layout and selection untouched.
        var compositor = CompositionTarget.GetCompositorForCurrentThread();
        var ease = compositor.CreateCubicBezierEasingFunction(new(0.18f, 0.85f), new(0.28f, 1f));
        var move = compositor.CreateVector3KeyFrameAnimation();
        move.Target = nameof(UIElement.Translation);
        move.Duration = TimeSpan.FromMilliseconds(220);
        move.DelayTime = delay;
        move.DelayBehavior = AnimationDelayBehavior.SetInitialValueBeforeDelay;
        move.StopBehavior = AnimationStopBehavior.SetToFinalValue;
        var inset = content.HorizontalAlignment == HorizontalAlignment.Right ? 6f : -6f;
        move.InsertKeyFrame(0f, new Vector3(inset, 10f, 0f));
        move.InsertKeyFrame(1f, Vector3.Zero, ease);

        var fade = compositor.CreateScalarKeyFrameAnimation();
        fade.Target = nameof(UIElement.Opacity);
        fade.Duration = TimeSpan.FromMilliseconds(150);
        fade.DelayTime = delay;
        fade.DelayBehavior = AnimationDelayBehavior.SetInitialValueBeforeDelay;
        fade.StopBehavior = AnimationStopBehavior.SetToFinalValue;
        fade.InsertKeyFrame(0f, 0f);
        fade.InsertKeyFrame(1f, 1f, ease);

        content.StartAnimation(move);
        content.StartAnimation(fade);
    }
}
