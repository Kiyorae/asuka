using System.Collections.Specialized;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;
using Windows.Storage.Pickers;
using Windows.System;
using WinRT.Interop;

namespace Asuka.App;

public sealed partial class LogConsoleWindow : Window
{
    private readonly AppEnvironment _environment;
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _refreshTimer;
    private List<LogEntryItem> _filtered = [];

    public LogConsoleWindow(AppEnvironment environment)
    {
        _environment = environment;
        InitializeComponent();
        _refreshTimer = RootGrid.DispatcherQueue.CreateTimer();
        _refreshTimer.Interval = TimeSpan.FromMilliseconds(150);
        _refreshTimer.IsRepeating = false;
        _refreshTimer.Tick += (_, _) => RefreshFilter();
        Title = "Asuka Log Console";
        WindowChrome.Configure(this, 1060, 700);
        RootGrid.RequestedTheme = WindowChrome.ToElementTheme(environment.Preferences.Theme);
        WireUiEvents();
        environment.Logs.CollectionChanged += Logs_CollectionChanged;
        environment.RawTraffic.CollectionChanged += RawTraffic_CollectionChanged;
        environment.PreferencesChanged += Environment_PreferencesChanged;
        Closed += LogConsoleWindow_Closed;
        InstallKeyboardAccelerators();
        RefreshFilter();
    }

    private void WireUiEvents()
    {
        CopySelectedButton.Click += CopySelected_Click;
        CopyFilteredButton.Click += CopyFiltered_Click;
        ExportButton.Click += Export_Click;
        ClearButton.Click += Clear_Click;
        SearchBox.TextChanged += SearchBox_TextChanged;
        CategoryBox.SelectionChanged += CategoryBox_SelectionChanged;
        LogList.SelectionChanged += LogList_SelectionChanged;
    }

    private void LogConsoleWindow_Closed(object sender, WindowEventArgs args)
    {
        _refreshTimer.Stop();
        _environment.Logs.CollectionChanged -= Logs_CollectionChanged;
        _environment.RawTraffic.CollectionChanged -= RawTraffic_CollectionChanged;
        _environment.PreferencesChanged -= Environment_PreferencesChanged;
    }

    private void Logs_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) => ScheduleRefresh();

    private void RawTraffic_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) => ScheduleRefresh();

    private void ScheduleRefresh()
    {
        if (!_refreshTimer.IsRunning)
        {
            _refreshTimer.Start();
        }
    }

    private void Environment_PreferencesChanged(object? sender, EventArgs e) =>
        RootGrid.RequestedTheme = WindowChrome.ToElementTheme(_environment.Preferences.Theme);

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e) => RefreshFilter();

    private void CategoryBox_SelectionChanged(object sender, SelectionChangedEventArgs e) => RefreshFilter();

    private void RefreshFilter()
    {
        if (SearchBox is null || CategoryBox is null)
        {
            return;
        }

        var allEntries = GetActivityEntries();
        var protocolEntries = _environment.RawTraffic.ToHashSet();
        var activeEntry = LogList.SelectedItem as LogEntryItem;
        var selectedEntries = LogList.SelectedItems.OfType<LogEntryItem>().ToArray();
        var query = SearchBox.Text.Trim();
        var category = CategoryBox.SelectedIndex;
        _filtered = allEntries.Where(entry =>
            (query.Length == 0 || entry.SearchText.Contains(query, StringComparison.OrdinalIgnoreCase))
            && (category == 0
                || (category == 1 && !protocolEntries.Contains(entry))
                || (category == 2 && protocolEntries.Contains(entry))
                || (category == 3 && entry.Category == "Connection")
                || (category == 4 && entry.IsError)
                || (category == 5 && entry.Category == "MCP")))
            .ToList();
        LogList.ItemsSource = _filtered;
        var retainedEntries = selectedEntries.Where(_filtered.Contains).ToArray();
        foreach (var entry in retainedEntries.Where(entry => !ReferenceEquals(entry, activeEntry)))
        {
            LogList.SelectedItems.Add(entry);
        }

        if (activeEntry is not null && retainedEntries.Contains(activeEntry))
        {
            LogList.SelectedItems.Add(activeEntry);
        }
        else if (retainedEntries.Length == 0)
        {
            DetailHeader.Text = "Select a log entry";
            DetailBox.Text = string.Empty;
        }

        var protocolCount = allEntries.Count(protocolEntries.Contains);
        StatusText.Text = $"{_filtered.Count} shown · {allEntries.Count} total ({allEntries.Count - protocolCount} app · {protocolCount} protocol)";
    }

    private void LogList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (LogList.SelectedItem is LogEntryItem selected)
        {
            DetailHeader.Text = selected.Header;
            DetailBox.Text = selected.Detail;
        }
        else
        {
            DetailHeader.Text = "Select a log entry";
            DetailBox.Text = string.Empty;
        }
    }

    private void CopySelected_Click(object sender, RoutedEventArgs e)
    {
        var selected = LogList.SelectedItems.OfType<LogEntryItem>().ToArray();
        if (selected.Length > 0)
        {
            CopyText(FormatEntries(selected));
        }
    }

    private void CopyFiltered_Click(object sender, RoutedEventArgs e) => CopyText(FormatEntries(_filtered));

    private async void Export_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new FileSavePicker
            {
                SuggestedStartLocation = PickerLocationId.DocumentsLibrary,
                SuggestedFileName = $"asuka-log-{DateTimeOffset.Now:yyyyMMdd-HHmmss}",
            };
            picker.FileTypeChoices.Add("Text log", [".log"]);
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));
            var file = await picker.PickSaveFileAsync();
            if (file is not null)
            {
                await Windows.Storage.FileIO.WriteTextAsync(file, FormatEntries(GetActivityEntries()));
                StatusText.Text = $"Exported {file.Path}";
            }
        }
        catch (Exception exception)
        {
            ErrorInfoBar.Title = "Export failed";
            _environment.ReportError("Log export failed", exception);
            ErrorInfoBar.Message = exception.Message;
            ErrorInfoBar.IsOpen = true;
        }
    }

    private void Clear_Click(object sender, RoutedEventArgs e)
    {
        _environment.ClearLogs();
        _environment.RawTraffic.Clear();
        DetailHeader.Text = "Select a log entry";
        DetailBox.Text = string.Empty;
    }

    private void InstallKeyboardAccelerators()
    {
        AddAccelerator(VirtualKey.F, VirtualKeyModifiers.Control, (_, _) => SearchBox.Focus(FocusState.Keyboard));
        AddAccelerator(VirtualKey.C, VirtualKeyModifiers.Control | VirtualKeyModifiers.Menu, (_, _) => CopySelected_Click(this, new RoutedEventArgs()));
        AddAccelerator(VirtualKey.C, VirtualKeyModifiers.Control | VirtualKeyModifiers.Shift, (_, _) => CopyFiltered_Click(this, new RoutedEventArgs()));
        AddAccelerator(VirtualKey.E, VirtualKeyModifiers.Control | VirtualKeyModifiers.Shift, (_, _) => Export_Click(this, new RoutedEventArgs()));
        AddAccelerator(VirtualKey.Delete, VirtualKeyModifiers.Control | VirtualKeyModifiers.Shift, (_, _) => Clear_Click(this, new RoutedEventArgs()));
    }

    private void AddAccelerator(
        VirtualKey key,
        VirtualKeyModifiers modifiers,
        TypedEventHandler<Microsoft.UI.Xaml.Input.KeyboardAccelerator, Microsoft.UI.Xaml.Input.KeyboardAcceleratorInvokedEventArgs> handler)
    {
        var accelerator = new Microsoft.UI.Xaml.Input.KeyboardAccelerator { Key = key, Modifiers = modifiers };
        accelerator.Invoked += handler;
        RootGrid.KeyboardAccelerators.Add(accelerator);
    }

    private static string FormatEntries(IEnumerable<LogEntryItem> entries) => string.Join(
        System.Environment.NewLine + System.Environment.NewLine,
        entries.Select(entry => $"[{entry.Header}]{System.Environment.NewLine}{entry.Detail}"));

    private List<LogEntryItem> GetActivityEntries() => _environment.Logs
        .Concat(_environment.RawTraffic)
        .OrderByDescending(entry => entry.Timestamp)
        .ToList();

    private void CopyText(string text)
    {
        try
        {
            var package = new DataPackage();
            package.SetText(text);
            Clipboard.SetContent(package);
            Clipboard.Flush();
        }
        catch (Exception exception)
        {
            ErrorInfoBar.Title = "Clipboard operation failed";
            ErrorInfoBar.Message = exception.Message;
            ErrorInfoBar.IsOpen = true;
            _environment.ReportError("Log copy failed", exception);
        }
    }
}
