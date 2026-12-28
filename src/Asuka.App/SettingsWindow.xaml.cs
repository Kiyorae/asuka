using Microsoft.UI.Xaml;

namespace Asuka.App;

public sealed partial class SettingsWindow : Window
{
    public SettingsWindow(AppEnvironment environment)
    {
        InitializeComponent();
        Title = "Asuka Settings";
        WindowChrome.Configure(this, 760, 650);
        RootGrid.RequestedTheme = WindowChrome.ToElementTheme(environment.Preferences.Theme);
        Editor.Initialize(environment, this);
        Closed += (_, _) => Editor.Dispose();
    }
}
