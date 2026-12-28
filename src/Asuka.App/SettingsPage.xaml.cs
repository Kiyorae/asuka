using Asuka.Protocols;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.ApplicationModel.DataTransfer;
using Windows.System;

namespace Asuka.App;

/// <summary>
/// An in-place editor for application settings. The hosting page owns its title and navigation.
/// </summary>
public sealed partial class SettingsPage : UserControl, IDisposable
{
    private sealed record TransportChoice(TransportMode Mode, string Label)
    {
        public override string ToString() => Label;
    }

    private static readonly TransportChoice[] OneBotTransportModes =
    [
        new(TransportMode.WebSocketServer, "WebSocket server"),
        new(TransportMode.WebSocketClient, "WebSocket client"),
        new(TransportMode.OneBotHttpServer, "HTTP server"),
    ];

    private AppEnvironment? _environment;
    private Window? _owner;
    private bool _initialized;
    private bool _disposed;
    private bool _isLoadingDraft;
    private bool _isUpdatingCompatibility;
    private bool _isSaving;
    private TransportMode _lastOneBotTransport = TransportMode.WebSocketServer;

    public SettingsPage()
    {
        InitializeComponent();
        InitializeAbout();
        WireUiEvents();
        InstallKeyboardAccelerators();
        ProtocolBox.ItemsSource = ProtocolChoice.All;
        // Keep this source stable. Rebinding it during protocol selection forces WinUI to
        // recreate the popup and can briefly put the pointer into its busy state.
        TransportBox.ItemsSource = OneBotTransportModes;
        ThemeBox.ItemsSource = Enum.GetValues<AppThemePreference>();
    }

    /// <summary>Associates the editor with its current application environment and host window.</summary>
    public void Initialize(AppEnvironment environment, Window owner)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(environment);
        ArgumentNullException.ThrowIfNull(owner);

        if (_initialized)
        {
            if (ReferenceEquals(_environment, environment) && ReferenceEquals(_owner, owner))
            {
                InitializeMcp(environment);
                LoadDraft();
                return;
            }

            throw new InvalidOperationException("SettingsPage is already initialized for a different host.");
        }

        _environment = environment;
        _owner = owner;
        if (owner is SettingsWindow) ResetButton.Content = "Cancel";
        InitializeMcp(environment);
        var diagnostics = environment.Diagnostics;
        ErrorReportingToggle.IsEnabled = diagnostics is not null;
        ErrorReportingToggle.IsOn = diagnostics?.Enabled == true;
        ErrorReportingStatus.Text = diagnostics is null
            ? "No Sentry project is configured. Error reporting is off."
            : "Reports include session health, startup timings, app events, protocol activity counts and redacted errors. Chat text, credentials, payloads and file paths are excluded. Sentry can infer your approximate location from the connection. Changes apply immediately.";
        ErrorReportingToggle.Toggled += ErrorReportingToggle_Toggled;
        _initialized = true;
        RootGrid.RequestedTheme = WindowChrome.ToElementTheme(environment.Preferences.Theme);
        ActivePersonaBox.ItemsSource = environment.Personas;
        BotPersonaBox.ItemsSource = environment.Personas;
        LoadDraft();
    }

    private void ErrorReportingToggle_Toggled(object sender, RoutedEventArgs e)
    {
        var diagnostics = _environment?.Diagnostics;
        if (diagnostics is null || diagnostics.Enabled == ErrorReportingToggle.IsOn) return;
        try
        {
            diagnostics.SetEnabled(ErrorReportingToggle.IsOn);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            ErrorReportingToggle.IsOn = diagnostics.Enabled;
            ErrorReportingStatus.Text = "Could not save the diagnostics preference. Check local storage permissions.";
        }
    }

    /// <summary>Reloads controls from the saved application preferences, discarding unsaved edits.</summary>
    public void LoadDraft()
    {
        if (_isSaving)
        {
            return;
        }

        LoadDraftCore();
    }

    private void LoadDraftCore()
    {
        var environment = RequireEnvironment();
        var draft = environment.Preferences;
        _isLoadingDraft = true;
        try
        {
            _lastOneBotTransport = draft.Transport is TransportMode.WebSocketServer or TransportMode.WebSocketClient or TransportMode.OneBotHttpServer
                ? draft.Transport
                : TransportMode.WebSocketServer;
            ProtocolBox.SelectedItem = ProtocolChoice.All.FirstOrDefault(choice => choice.Kind == draft.Protocol);
            SelectedTransport = draft.Protocol.IsOneBot() ? _lastOneBotTransport : null;
            HostBox.Text = draft.Host;
            PortBox.Value = draft.Port;
            PathBox.Text = draft.Path;
            AdvertisedHostBox.Text = draft.AdvertisedHost ?? string.Empty;
            TokenBox.Password = draft.AccessToken;
            ApplicationIdBox.Text = draft.ApplicationId;
            QqGuildSwitch.IsOn = draft.QqGuildEvents;
            WebhookBox.Text = draft.WebhookUrls;
            OneBotWebhookBox.Text = draft.OneBotWebhookUrls;
            WebhookSecretBox.Password = draft.OneBotWebhookSecret;
            WebhookTimeoutBox.Value = draft.OneBotWebhookTimeoutMilliseconds;
            ReconnectSwitch.IsOn = draft.AutoReconnect;
            ReconnectBox.Value = draft.ReconnectSeconds;
            RateLimitBox.Value = draft.OneBotRateLimitMilliseconds;
            HeartbeatSwitch.IsOn = draft.HeartbeatEnabled;
            HeartbeatIntervalBox.Value = draft.HeartbeatIntervalMilliseconds;
            HttpEventsSwitch.IsOn = draft.OneBotHttpEventsEnabled;
            HttpEventBufferBox.Value = draft.OneBotHttpEventBufferSize;
            SelfEventsSwitch.IsOn = draft.PostSelfEvents;
            ActivePersonaBox.SelectedItem = environment.Personas.FirstOrDefault(item =>
                item.Id == (draft.ActiveUserId ?? draft.PersonaId));
            BotPersonaBox.SelectedItem = environment.Personas.FirstOrDefault(item =>
                item.Id == (draft.BotUserId ?? draft.PersonaId));
            BotPersonaBox.IsEnabled = !environment.IsShowcaseMode;
            ThemeBox.SelectedItem = draft.Theme;
            DemoModeSwitch.IsOn = environment.DemoModeEnabledForNextLaunch;
            UpdateDemoModeState();
            ValidationInfoBar.IsOpen = false;
            UpdateCompatibility();
            UpdateEndpointPreview();
        }
        finally
        {
            _isLoadingDraft = false;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        DisposeAbout();
        _initialized = false;
        _environment = null;
        _owner = null;
    }

    private void WireUiEvents()
    {
        TokenBox.PasswordChanged += (_, _) =>
        {
            CopyTokenButton.IsEnabled = TokenBox.Password.Length > 0;
            ResetTokenFeedback();
        };
        ProtocolBox.SelectionChanged += ProtocolBox_SelectionChanged;
        TransportBox.SelectionChanged += TransportBox_SelectionChanged;
        HostBox.TextChanged += ConnectionTextBox_TextChanged;
        PathBox.TextChanged += ConnectionTextBox_TextChanged;
        AdvertisedHostBox.TextChanged += ConnectionTextBox_TextChanged;
        PortBox.ValueChanged += PortBox_ValueChanged;
        OpenDataFolderButton.Click += OpenDataFolder_Click;
        ResetButton.Click += Reset_Click;
        SaveButton.Click += Save_Click;
        DemoModeSwitch.Toggled += (_, _) =>
        {
            if (!_isLoadingDraft && !_isSaving && _initialized && !_disposed) UpdateDemoModeState();
        };
    }

    private int _copyRevision;

    private void ResetTokenFeedback()
    {
        _copyRevision++;
        CopyTokenIcon.Symbol = Symbol.Copy;
        TokenRow.Description = SelectedTransport == TransportMode.WebSocketClient && SelectedProtocol?.IsOneBot() == true
            ? "Use the token required by the WebSocket server, or leave blank."
            : "Generated automatically if left blank when saving.";
    }

    private async void CopyToken_Click(object sender, RoutedEventArgs args)
    {
        if (_disposed || !CopyTokenButton.IsEnabled) return;
        var revision = ++_copyRevision;
        var copied = TryCopySecret(() => TokenBox.Password);
        CopyTokenIcon.Symbol = copied ? Symbol.Accept : Symbol.Copy;
        TokenRow.Description = copied ? $"{TokenRow.Header} copied." : "Could not copy to the clipboard. Try again.";
        await Task.Delay(TimeSpan.FromSeconds(2));
        if (!_disposed && revision == _copyRevision) ResetTokenFeedback();
    }

    private static bool TryCopySecret(Func<string> getText)
    {
        try
        {
            var text = getText();
            if (string.IsNullOrEmpty(text)) return false;
            var package = new DataPackage();
            package.SetText(text);
            return Clipboard.SetContentWithOptions(package, new ClipboardContentOptions
            {
                IsAllowedInHistory = false,
                IsRoamable = false,
            });
        }
        catch (Exception)
        {
            // Clipboard and configuration errors must not expose the secret.
            return false;
        }
    }

    private void InstallKeyboardAccelerators()
    {
        var save = new KeyboardAccelerator { Key = VirtualKey.S, Modifiers = VirtualKeyModifiers.Control };
        save.Invoked += (_, args) =>
        {
            if (Visibility != Visibility.Visible || !_initialized || _disposed)
            {
                return;
            }

            args.Handled = true;
            if (!_isSaving)
            {
                Save_Click(this, new RoutedEventArgs());
            }
        };
        RootGrid.KeyboardAccelerators.Add(save);

        var reset = new KeyboardAccelerator { Key = VirtualKey.Escape };
        reset.Invoked += (_, args) =>
        {
            if (Visibility != Visibility.Visible || !_initialized || _disposed)
            {
                return;
            }

            args.Handled = true;
            if (!_isSaving)
            {
                ResetOrClose();
            }
        };
        RootGrid.KeyboardAccelerators.Add(reset);
    }

    private async void Save_Click(object sender, RoutedEventArgs e)
    {
        if (_isSaving)
        {
            return;
        }

        _isSaving = true;
        SettingsEditor.IsEnabled = false;
        SaveButton.IsEnabled = false;
        ResetButton.IsEnabled = false;
        SaveButton.Content = "Saving…";
        var settingsSaved = false;
        try
        {
            var environment = RequireEnvironment();
            var demoEnabled = DemoModeSwitch.IsOn;
            var restartForDemo = demoEnabled != environment.IsShowcaseMode;
            ValidationInfoBar.IsOpen = false;
            var protocol = SelectedProtocol is ProtocolKind selectedProtocol
                ? selectedProtocol
                : ProtocolKind.OneBotV11;
            var transport = SelectedTransport ?? TransportMode.WebSocketServer;
            var port = double.IsFinite(PortBox.Value) && PortBox.Value is >= 1 and <= 65535
                ? (ushort)PortBox.Value
                : throw new InvalidOperationException("Port must be between 1 and 65535.");
            var reconnect = double.IsFinite(ReconnectBox.Value) && ReconnectBox.Value is >= 1 and <= 60
                ? (int)ReconnectBox.Value
                : throw new InvalidOperationException("Reconnect delay must be between 1 and 60 seconds.");
            var rateLimit = double.IsFinite(RateLimitBox.Value) && RateLimitBox.Value is >= 0 and <= 3_600_000
                && Math.Truncate(RateLimitBox.Value) == RateLimitBox.Value ? (int)RateLimitBox.Value
                : throw new InvalidOperationException("Rate limit interval must be a whole number between 0 and 3600000 ms.");
            var activePersona = ActivePersonaBox.SelectedItem as PersonaItem
                ?? throw new InvalidOperationException("Choose a sending identity.");
            var heartbeatInterval = double.IsFinite(HeartbeatIntervalBox.Value)
                && HeartbeatIntervalBox.Value is >= 1 and <= int.MaxValue
                && Math.Truncate(HeartbeatIntervalBox.Value) == HeartbeatIntervalBox.Value
                    ? (int)HeartbeatIntervalBox.Value
                    : throw new InvalidOperationException("Heartbeat interval must be a positive whole number of milliseconds.");
            var webhookTimeout = double.IsFinite(WebhookTimeoutBox.Value)
                && WebhookTimeoutBox.Value is >= 0 and <= 4_294_967_294L
                && Math.Truncate(WebhookTimeoutBox.Value) == WebhookTimeoutBox.Value
                    ? (long)WebhookTimeoutBox.Value
                    : throw new InvalidOperationException("WebHook timeout must be a whole number between 0 and 4294967294 ms.");
            var eventBufferSize = double.IsFinite(HttpEventBufferBox.Value)
                && HttpEventBufferBox.Value is >= 0 and <= int.MaxValue
                && Math.Truncate(HttpEventBufferBox.Value) == HttpEventBufferBox.Value
                    ? (int)HttpEventBufferBox.Value
                    : throw new InvalidOperationException("Event buffer size must be a nonnegative whole number.");
            var botPersona = BotPersonaBox.SelectedItem as PersonaItem
                ?? throw new InvalidOperationException("Choose a bot account.");
            var theme = ThemeBox.SelectedItem is AppThemePreference selectedTheme
                ? selectedTheme
                : AppThemePreference.System;
            var preferences = new AppPreferences
            {
                Protocol = protocol,
                Transport = protocol.SelectTransport(transport),
                Host = HostBox.Text,
                Port = port,
                Path = PathBox.Text,
                AdvertisedHost = string.IsNullOrWhiteSpace(AdvertisedHostBox.Text) ? null : AdvertisedHostBox.Text.Trim(),
                AccessToken = TokenBox.Password,
                ApplicationId = ApplicationIdBox.Text.Trim(),
                QqGuildEvents = QqGuildSwitch.IsOn,
                WebhookUrls = WebhookBox.Text,
                OneBotWebhookUrls = OneBotWebhookBox.Text,
                OneBotWebhookSecret = WebhookSecretBox.Password,
                OneBotWebhookTimeoutMilliseconds = webhookTimeout,
                AutoReconnect = ReconnectSwitch.IsOn,
                ReconnectSeconds = reconnect,
                OneBotRateLimitMilliseconds = rateLimit,
                HeartbeatEnabled = HeartbeatSwitch.IsOn,
                HeartbeatIntervalMilliseconds = heartbeatInterval,
                OneBotHttpEventsEnabled = HttpEventsSwitch.IsOn,
                OneBotHttpEventBufferSize = eventBufferSize,
                PostSelfEvents = SelfEventsSwitch.IsOn,
                ActiveUserId = activePersona.Id,
                BotUserId = botPersona.Id,
                Theme = theme,
            };
            await environment.ApplyPreferencesAsync(preferences, reconnect: !restartForDemo);
            await environment.SaveDemoModeAsync(demoEnabled, protocol);
            settingsSaved = true;
            if (_disposed) return;
            LoadDraftCore();
            RootGrid.RequestedTheme = WindowChrome.ToElementTheme(environment.Preferences.Theme);
            ValidationInfoBar.Title = "Settings saved";
            ValidationInfoBar.Message = "Your changes are now active.";
            ValidationInfoBar.Severity = InfoBarSeverity.Success;
            ValidationInfoBar.IsOpen = true;
            if (restartForDemo)
            {
                SaveButton.Content = "Restarting…";
                ValidationInfoBar.Message = "Settings saved. Restarting to switch workspaces…";
                await ((App)Application.Current).RestartForDemoModeAsync(environment.DemoModeForNextLaunch);
            }
            else if (_owner is SettingsWindow window)
            {
                window.Close();
            }
        }
        catch (Exception exception)
        {
            if (_disposed) return;
            ValidationInfoBar.Title = settingsSaved ? "Settings saved; restart needed" : "Settings couldn't be saved";
            ValidationInfoBar.Message = exception.Message;
            ValidationInfoBar.Severity = InfoBarSeverity.Error;
            ValidationInfoBar.IsOpen = true;
            _environment?.ReportError(settingsSaved ? "Restart failed" : "Settings save failed", exception);
        }
        finally
        {
            _isSaving = false;
            if (!_disposed)
            {
                SettingsEditor.IsEnabled = true;
                SaveButton.IsEnabled = true;
                ResetButton.IsEnabled = true;
                UpdateDemoModeState();
            }
        }
    }

    private void UpdateDemoModeState()
    {
        if (_environment is not { } environment) return;
        var needsRestart = DemoModeSwitch.IsOn != environment.IsShowcaseMode;
        if (!_isSaving) SaveButton.Content = needsRestart ? "Save and restart" : "Save";
        DemoModeHint.Text = needsRestart
            ? "Save and restart to switch workspaces. Unsent message drafts will be cleared."
            : environment.IsShowcaseMode
                ? "Sample conversations use a separate workspace."
                : "Try sample conversations in a separate workspace. Requires a restart.";
    }

    private void Reset_Click(object sender, RoutedEventArgs e) => ResetOrClose();

    private void ResetOrClose()
    {
        if (_owner is SettingsWindow window) window.Close();
        else LoadDraft();
    }

    private ProtocolKind? SelectedProtocol => (ProtocolBox.SelectedItem as ProtocolChoice)?.Kind;

    private TransportMode? SelectedTransport
    {
        get => (TransportBox.SelectedItem as TransportChoice)?.Mode;
        set => TransportBox.SelectedItem = OneBotTransportModes.FirstOrDefault(choice => choice.Mode == value);
    }

    private void ProtocolBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isLoadingDraft || _isUpdatingCompatibility)
        {
            return;
        }

        UpdateCompatibility();
        UpdateEndpointPreview();
    }

    private void TransportBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isLoadingDraft || _isUpdatingCompatibility)
        {
            return;
        }

        if (SelectedProtocol is not ProtocolKind protocol || !protocol.IsOneBot())
        {
            return;
        }

        if (SelectedTransport is TransportMode transport)
        {
            _lastOneBotTransport = transport;
        }

        UpdateCompatibility();
        UpdateEndpointPreview();
    }

    private void ConnectionTextBox_TextChanged(object sender, TextChangedEventArgs e) => UpdateEndpointPreview();

    private void PortBox_ValueChanged(NumberBox sender, NumberBoxValueChangedEventArgs args) => UpdateEndpointPreview();

    private void UpdateCompatibility()
    {
        if (_isUpdatingCompatibility || SelectedProtocol is not ProtocolKind protocol)
        {
            return;
        }

        _isUpdatingCompatibility = true;
        try
        {
            RateLimitRow.Visibility = WebhookSecretRow.Visibility =
                protocol == ProtocolKind.OneBotV11 ? Visibility.Visible : Visibility.Collapsed;
            ApplicationIdRow.Visibility = protocol.IsBotApi() ? Visibility.Visible : Visibility.Collapsed;
            QqGuildRow.Visibility = protocol == ProtocolKind.QqOfficial ? Visibility.Visible : Visibility.Collapsed;
            var credential = protocol is ProtocolKind.QqOfficial or ProtocolKind.Feishu ? "App secret"
                : protocol == ProtocolKind.Discord ? "Bot token" : "Access token";
            ResetTokenFeedback();
            TokenRow.Header = credential;
            AutomationProperties.SetName(TokenBox, credential);
            var copyLabel = $"Copy {credential.ToLowerInvariant()}";
            AutomationProperties.SetName(CopyTokenButton, copyLabel);
            ToolTipService.SetToolTip(CopyTokenButton, copyLabel);
            WebhookRow.Visibility = protocol.IsBotApi() ? Visibility.Collapsed : Visibility.Visible;
            MilkyWebhookRow.Visibility = protocol == ProtocolKind.Milky ? Visibility.Visible : Visibility.Collapsed;
            HeartbeatRow.Visibility = OneBotWebhookRow.Visibility = WebhookTimeoutRow.Visibility =
                protocol.IsOneBot() ? Visibility.Visible : Visibility.Collapsed;
            var effectiveTransport = SelectedTransport ?? _lastOneBotTransport;
            var polling = protocol == ProtocolKind.OneBotV12 && effectiveTransport == TransportMode.OneBotHttpServer;
            HttpEventsRow.Visibility = polling ? Visibility.Visible : Visibility.Collapsed;
            var reconnect = protocol.IsOneBot() && effectiveTransport == TransportMode.WebSocketClient;
            ReconnectRow.Visibility = reconnect ? Visibility.Visible : Visibility.Collapsed;
            PathRow.Visibility = protocol.IsOneBot() && effectiveTransport != TransportMode.OneBotHttpServer
                ? Visibility.Visible : Visibility.Collapsed;
            if (!protocol.IsOneBot())
            {
                if (SelectedTransport is TransportMode mode)
                {
                    _lastOneBotTransport = mode;
                }

                SelectedTransport = null;
                TransportBox.PlaceholderText = protocol == ProtocolKind.Milky ? "Milky service" : "Bot API service";
                TransportBox.IsEnabled = false;
                PathBox.IsEnabled = false;
                WebhookBox.IsEnabled = protocol == ProtocolKind.Milky;
                return;
            }

            TransportBox.IsEnabled = true;
            TransportBox.PlaceholderText = "Choose a transport";
            PathBox.IsEnabled = true;
            WebhookBox.IsEnabled = false;
            if (SelectedTransport is null)
            {
                SelectedTransport = _lastOneBotTransport;
            }
        }
        finally
        {
            _isUpdatingCompatibility = false;
        }
    }

    private void UpdateEndpointPreview()
    {
        var host = string.IsNullOrWhiteSpace(HostBox.Text) ? "127.0.0.1" : HostBox.Text.Trim();
        var port = double.IsFinite(PortBox.Value) && PortBox.Value is >= 1 and <= 65535 ? (int)PortBox.Value : 5700;
        var advertisedHost = string.IsNullOrWhiteSpace(AdvertisedHostBox.Text) ? host : AdvertisedHostBox.Text.Trim();
        if (SelectedProtocol is ProtocolKind botApi && botApi.IsBotApi())
        {
            EndpointPreview.Text = AppPreferences.BotApiEndpointPreview(botApi, host, port);
            return;
        }
        if (SelectedProtocol is ProtocolKind.Milky)
        {
            EndpointPreview.Text = $"HTTP API: http://{host}:{port}/api/*    Events: ws://{host}:{port}/event\nMedia URLs: http://{advertisedHost}:{port}/assets/*";
            return;
        }

        if (SelectedTransport is TransportMode.OneBotHttpServer)
        {
            var endpoint = SelectedProtocol is ProtocolKind.OneBotV12 ? "POST / · get_latest_events polling" : "GET/POST /<action>";
            EndpointPreview.Text = $"HTTP API: http://{host}:{port} · {endpoint}\nMedia URLs: http://{advertisedHost}:{port}/assets/*";
            return;
        }

        var path = string.IsNullOrWhiteSpace(PathBox.Text)
            ? SelectedProtocol is ProtocolKind.OneBotV12 ? "/onebot/v12/ws" : "/onebot/v11/ws"
            : PathBox.Text.Trim();
        if (path.Length == 0 || path[0] != '/')
        {
            path = $"/{path}";
        }

        EndpointPreview.Text = $"WebSocket: ws://{host}:{port}{path}\nMedia URLs: http://{advertisedHost}:{port}/assets/*";
    }

    private async void OpenDataFolder_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var environment = RequireEnvironment();
            var folder = await Windows.Storage.StorageFolder.GetFolderFromPathAsync(
                Path.GetDirectoryName(environment.Store.DatabasePath)
                ?? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));
            if (!await Launcher.LaunchFolderAsync(folder))
            {
                throw new InvalidOperationException("Windows could not open the Asuka data folder.");
            }
        }
        catch (Exception exception)
        {
            ValidationInfoBar.Title = "Data folder couldn't be opened";
            ValidationInfoBar.Message = exception.Message;
            ValidationInfoBar.Severity = InfoBarSeverity.Error;
            ValidationInfoBar.IsOpen = true;
            _environment?.ReportError("Data folder could not be opened", exception);
        }
    }

    private AppEnvironment RequireEnvironment() => _initialized && _environment is not null
        ? _environment
        : throw new InvalidOperationException("SettingsPage must be initialized before it is used.");
}
