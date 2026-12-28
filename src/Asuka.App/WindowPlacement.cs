using System.Text.Json;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Windows.Graphics;

namespace Asuka.App;

public sealed partial class AppEnvironment
{
    internal AppStoragePaths WindowPlacementStorage => _storagePaths;
}

internal static class WindowPlacement
{
    private sealed record Placement(int X, int Y, int Width, int Height, bool Maximized);

    private static readonly JsonSerializerOptions JsonOptions = new() { RespectRequiredConstructorParameters = true };

    public static void Configure(Window window)
    {
        var placementId = window switch
        {
            MainWindow => "Asuka.Main",
            SettingsWindow => "Asuka.Settings",
            LogConsoleWindow => "Asuka.LogConsole",
            _ => null,
        };

        if (placementId is null) return;

        var storage = ((App)Application.Current).Environment.WindowPlacementStorage;
        var root = Path.GetDirectoryName(storage.SettingsPath)!;
        TrackWindow(window, Path.Combine(root, $"{placementId}.placement.json"));
    }

    private static void TrackWindow(Window window, string path)
    {
        var appWindow = window.AppWindow;
        var saved = Load(path);
        if (saved is not null && GetVisibleBounds(saved) is { } bounds)
        {
            appWindow.MoveAndResize(bounds);
            if (saved.Maximized) window.Activated += MaximizeOnce;
        }

        var placement = NormalPlacement(appWindow);
        appWindow.Changed += TrackPlacement;
        window.Closed += (_, _) =>
        {
            appWindow.Changed -= TrackPlacement;
            Save(path, placement);
        };

        void MaximizeOnce(object sender, WindowActivatedEventArgs args)
        {
            window.Activated -= MaximizeOnce;
            if (appWindow.Presenter is OverlappedPresenter { IsMaximizable: true } presenter)
                presenter.Maximize();
        }

        void TrackPlacement(AppWindow sender, AppWindowChangedEventArgs args)
        {
            if (sender.Presenter is not OverlappedPresenter presenter) return;
            // Preserve the restore rectangle when maximized and ignore minimization.
            if (presenter.State == OverlappedPresenterState.Restored)
                placement = NormalPlacement(sender);
            else if (presenter.State == OverlappedPresenterState.Maximized)
                placement = placement with { Maximized = true };
        }
    }

    private static Placement NormalPlacement(AppWindow window)
    {
        var position = window.Position;
        var size = window.Size;
        return new(position.X, position.Y, size.Width, size.Height, false);
    }

    private static RectInt32? GetVisibleBounds(Placement saved)
    {
        if (saved.Width is < 320 or > 65535 || saved.Height is < 200 or > 65535 ||
            (long)saved.X + saved.Width > int.MaxValue ||
            (long)saved.Y + saved.Height > int.MaxValue) return null;

        var rect = new RectInt32(saved.X, saved.Y, saved.Width, saved.Height);
        var display = DisplayArea.GetFromRect(rect, DisplayAreaFallback.Primary);
        // WorkArea is display-relative. MoveAndResize expects screen coordinates.
        var work = display.WorkArea;
        if (work.Width <= 0 || work.Height <= 0) return null;
        var left = display.OuterBounds.X + work.X;
        var top = display.OuterBounds.Y + work.Y;
        var width = Math.Min(saved.Width, work.Width);
        var height = Math.Min(saved.Height, work.Height);
        return new RectInt32(
            Math.Clamp(saved.X, left, left + work.Width - width),
            Math.Clamp(saved.Y, top, top + work.Height - height),
            width, height);
    }

    private static Placement? Load(string path)
    {
        try
        {
            if (new FileInfo(path) is not { Exists: true, Length: <= 4096 }) return null;
            return JsonSerializer.Deserialize<Placement>(File.ReadAllText(path), JsonOptions);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    private static void Save(string path, Placement placement)
    {
        try
        {
            var temporary = path + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(placement, JsonOptions));
            File.Move(temporary, path, overwrite: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Placement is optional. A read-only workspace must still close normally.
        }
    }
}
