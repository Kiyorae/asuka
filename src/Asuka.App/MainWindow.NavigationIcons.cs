using Microsoft.UI.Xaml.Controls;

namespace Asuka.App;

public sealed partial class MainWindow
{
    private void AppNavigationView_ItemInvoked(NavigationView sender, NavigationViewItemInvokedEventArgs args)
    {
        if (_closed || args.InvokedItemContainer is not NavigationViewItem { Icon: FontIcon icon } item) return;
        switch (item.Tag)
        {
            case "messages":
                FluentMotion.Pulse(icon, 1.14f, -7f);
                break;
            case "people":
                FluentMotion.Pulse(icon, 1.16f);
                break;
            case "logs":
                FluentMotion.Pulse(icon, 1.08f, 5f);
                break;
            case "account":
                FluentMotion.Pulse(icon, 0.9f);
                break;
        }
    }
}
