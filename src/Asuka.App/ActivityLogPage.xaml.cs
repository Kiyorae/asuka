using System.Collections.Specialized;
using System.Collections.ObjectModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Data;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;
using Windows.Storage.Pickers;
using Windows.System;
using WinRT.Interop;

namespace Asuka.App;

/// <summary>
/// In-window activity console that combines application logs and raw protocol traffic.
/// </summary>
public sealed partial class ActivityLogPage : UserControl, IDisposable
{
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _refreshTimer;
    private List<LogEntryItem> _filtered = [];
    private readonly ObservableCollection<ActivityLogRow> _visible = [];
    private Button _sortHeader;
    private bool _descending = true;
    private AppEnvironment? _environment;
    private Window? _owner;
    private bool _disposed;
    private bool _initialized;

    public ActivityLogPage()
    {
        InitializeComponent();
        _sortHeader = TimeHeader;
        LogList.ItemsSource = _visible;
        _refreshTimer = RootGrid.DispatcherQueue.CreateTimer();
        _refreshTimer.Interval = TimeSpan.FromMilliseconds(150);
        _refreshTimer.IsRepeating = false;
        _refreshTimer.Tick += (_, _) => RefreshFilter();
        WireUiEvents();
        InstallKeyboardAccelerators();
    }

    /// <summary>Attaches the page to its application environment. Repeated calls are safe.</summary>
    public void Initialize(AppEnvironment environment, Window owner)
    {
        ArgumentNullException.ThrowIfNull(environment);
        ArgumentNullException.ThrowIfNull(owner);
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (_initialized && ReferenceEquals(_environment, environment) && ReferenceEquals(_owner, owner))
        {
            Refresh();
            return;
        }

        DetachEnvironment();
        _environment = environment;
        _owner = owner;
        _initialized = true;
        RootGrid.RequestedTheme = WindowChrome.ToElementTheme(environment.Preferences.Theme);
        environment.Logs.CollectionChanged += Logs_CollectionChanged;
        environment.RawTraffic.CollectionChanged += RawTraffic_CollectionChanged;
        environment.PreferencesChanged += Environment_PreferencesChanged;
        Refresh();
    }

    /// <summary>Immediately refreshes the merged, filtered activity list.</summary>
    public void Refresh()
    {
        if (_initialized && !_disposed)
        {
            RefreshFilter();
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _refreshTimer.Stop();
        DetachEnvironment();
    }

    private void LogRow_Loaded(object sender, RoutedEventArgs e)
    {
        var grid = (Grid)sender;
        if (grid.ColumnDefinitions.Count != 0) return;

        // Recycled rows keep the same column bindings and resolve the menu target on opening.
        foreach (var header in LogHeader.ColumnDefinitions)
        {
            var column = new ColumnDefinition { MinWidth = header.MinWidth };
            BindingOperations.SetBinding(column, ColumnDefinition.WidthProperty,
                new Binding { Source = header, Path = new PropertyPath(nameof(ColumnDefinition.Width)) });
            grid.ColumnDefinitions.Add(column);
        }
        grid.ContextFlyout = CreateEntryMenu();
    }

    private void ResizeColumn_DragDelta(object sender, DragDeltaEventArgs e)
    {
        var column = LogHeader.ColumnDefinitions[Grid.GetColumn((Thumb)sender)];
        column.Width = new GridLength(Math.Max(column.MinWidth, column.ActualWidth + e.HorizontalChange));
    }

    private void SortColumn_Click(object sender, RoutedEventArgs e)
    {
        _sortHeader.Content = _sortHeader.Tag;
        var header = (Button)sender;
        _descending = header == _sortHeader ? !_descending : header == TimeHeader;
        _sortHeader = header;
        _sortHeader.Content = $"{_sortHeader.Tag} {(_descending ? "↓" : "↑")}";
        Refresh();
    }

    private IEnumerable<LogEntryItem> SortEntries(IEnumerable<LogEntryItem> entries)
    {
        if (_sortHeader == TimeHeader)
            return _descending ? entries : entries.Reverse();

        string Key(LogEntryItem entry) => _sortHeader == TypeHeader ? entry.Kind
            : _sortHeader == SummaryHeader ? entry.Summary : entry.Protocol ?? "App";
        return _descending ? entries.OrderByDescending(Key, StringComparer.CurrentCultureIgnoreCase)
            : entries.OrderBy(Key, StringComparer.CurrentCultureIgnoreCase);
    }

    private void WireUiEvents()
    {
        CopySelectedButton.Click += CopySelected_Click;
        CopyFilteredButton.Click += CopyFiltered_Click;
        ExportButton.Click += Export_Click;
        ClearButton.Click += Clear_Click;
        SearchBox.TextChanged += SearchBox_TextChanged;
        CategoryBox.SelectionChanged += CategoryBox_SelectionChanged;
        LogList.SelectionChanged += (_, _) => ShowDetail();
    }

    private void DetachEnvironment()
    {
        if (_environment is not null)
        {
            _environment.Logs.CollectionChanged -= Logs_CollectionChanged;
            _environment.RawTraffic.CollectionChanged -= RawTraffic_CollectionChanged;
            _environment.PreferencesChanged -= Environment_PreferencesChanged;
        }

        _environment = null;
        _owner = null;
        _initialized = false;
    }

    private void Logs_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) => ScheduleRefresh();

    private void RawTraffic_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) => ScheduleRefresh();

    private void ScheduleRefresh()
    {
        if (!_disposed && _initialized && Visibility == Visibility.Visible && !_refreshTimer.IsRunning)
        {
            _refreshTimer.Start();
        }
    }

    private void Environment_PreferencesChanged(object? sender, EventArgs e)
    {
        if (_environment is not null)
        {
            RootGrid.RequestedTheme = WindowChrome.ToElementTheme(_environment.Preferences.Theme);
        }
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e) => Refresh();

    private void CategoryBox_SelectionChanged(object sender, SelectionChangedEventArgs e) => Refresh();

    private void RefreshFilter()
    {
        var environment = _environment;
        if (environment is null || SearchBox is null || CategoryBox is null)
        {
            return;
        }

        var allEntries = GetActivityEntries(environment);
        var protocolEntries = environment.RawTraffic.ToHashSet();
        var rows = _visible.ToDictionary(row => row.Entry);
        var query = SearchBox.Text.Trim();
        var category = CategoryBox.SelectedIndex;
        _filtered = SortEntries(allEntries.Where(entry =>
            (query.Length == 0 || entry.SearchText.Contains(query, StringComparison.OrdinalIgnoreCase))
            && (category == 0
                || (category == 1 && !protocolEntries.Contains(entry))
                || (category == 2 && protocolEntries.Contains(entry))
                || (category == 3 && entry.Category == "Connection")
                || (category == 4 && entry.IsError)
                || (category == 5 && entry.Category == "MCP"))))
            .ToList();
        EmptyLog.Visibility = _filtered.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        // Retain row identity and checkbox state across incremental traffic updates.
        CollectionSync.Apply(_visible, _filtered.Select(entry =>
            rows.TryGetValue(entry, out var row) ? row : new ActivityLogRow(entry)).ToList());
        ShowDetail();

        var protocolCount = allEntries.Count(protocolEntries.Contains);
        StatusText.Text = $"{_filtered.Count} shown · {allEntries.Count} total ({allEntries.Count - protocolCount} app · {protocolCount} protocol)";
    }

    private void ShowDetail()
    {
        var entry = (LogList.SelectedItem as ActivityLogRow)?.Entry;
        DetailHeader.Text = entry?.Header ?? "Select a log entry";
        if (DetailBox.Text != (entry?.Detail ?? string.Empty))
        {
            DetailBox.Text = entry?.Detail ?? string.Empty;
        }
    }

    private MenuFlyout CreateEntryMenu()
    {
        var menu = new MenuFlyout();
        var copyEntry = new MenuFlyoutItem { Text = "Copy entry" };
        var copySummary = new MenuFlyoutItem { Text = "Copy summary" };
        var copyDetail = new MenuFlyoutItem { Text = "Copy detail" };
        menu.Items.Add(copyEntry);
        menu.Items.Add(copySummary);
        menu.Items.Add(copyDetail);

        // A context click need not select the target row.
        LogEntryItem? target = null;
        menu.Opening += (_, _) =>
        {
            target = (menu.Target?.DataContext as ActivityLogRow)?.Entry;
            copyEntry.IsEnabled = copySummary.IsEnabled = copyDetail.IsEnabled = target is not null;
        };
        copyEntry.Click += (_, _) => { if (target is not null) CopyText(FormatEntries([target])); };
        copySummary.Click += (_, _) => { if (target is not null) CopyText(target.Summary); };
        copyDetail.Click += (_, _) => { if (target is not null) CopyText(target.Detail); };
        return menu;
    }

    private void CopySelected_Click(object sender, RoutedEventArgs e)
    {
        var selected = _visible.Where(row => row.IsPicked).Select(row => row.Entry).ToList();
        if (selected.Count == 0 && LogList.SelectedItem is ActivityLogRow current)
        {
            selected.Add(current.Entry);
        }

        if (selected.Count > 0)
        {
            CopyText(FormatEntries(selected));
        }
    }

    private void CopyFiltered_Click(object sender, RoutedEventArgs e) => CopyText(FormatEntries(_filtered));

    private async void Export_Click(object sender, RoutedEventArgs e)
    {
        var environment = _environment;
        var owner = _owner;
        if (environment is null || owner is null)
        {
            return;
        }

        try
        {
            var picker = new FileSavePicker
            {
                SuggestedStartLocation = PickerLocationId.DocumentsLibrary,
                SuggestedFileName = $"asuka-log-{DateTimeOffset.Now:yyyyMMdd-HHmmss}",
            };
            picker.FileTypeChoices.Add("Text log", [".log"]);
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(owner));
            var file = await picker.PickSaveFileAsync();
            if (file is not null)
            {
                await Windows.Storage.FileIO.WriteTextAsync(file, FormatEntries(GetActivityEntries(environment)));
                StatusText.Text = $"Exported {file.Path}";
            }
        }
        catch (Exception exception)
        {
            ErrorInfoBar.Title = "Export failed";
            _environment?.ReportError("Log export failed", exception);
            ErrorInfoBar.Message = exception.Message;
            ErrorInfoBar.IsOpen = true;
        }
    }

    private void Clear_Click(object sender, RoutedEventArgs e)
    {
        if (_environment is null)
        {
            return;
        }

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

    private static List<LogEntryItem> GetActivityEntries(AppEnvironment environment) => environment.Logs
        .Concat(environment.RawTraffic)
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
            _environment?.ReportError("Log copy failed", exception);
        }
    }
}
