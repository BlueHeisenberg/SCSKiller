using SCSKiller.Core.App;
using SCSKiller.Ui.Platform;

namespace SCSKiller.Ui;

public sealed partial class MainWindow
{
    void TrackPlacement() { }

    (double Width, double Height)? RestoreBounds(WindowBounds saved)
    {
        var client = WindowPlacement.Restore(hwnd, saved);
        // the first placement kept to the minimums of a larger screen
        return client != null && FitMinimums() ? WindowPlacement.Restore(hwnd, saved) : client;
    }

    partial void FitScreen(bool first)
    {
        if (Screens.ScreenFromWindow(this) is not { } screen) return;
        FitMinimums();
        if (WindowPlacement.Fit(hwnd, screen.WorkingArea, Screens.All.Select(s => s.WorkingArea), first ? (Width * screen.Scaling, Height * screen.Scaling) : null) is { } client) (Width, Height) = client;
    }

    /// <summary>Lowers the minimum size to the monitor's work area where that is smaller. True: it was.</summary>
    bool FitMinimums()
    {
        if (Screens.ScreenFromWindow(this) is not { } screen) return false;
        // Avalonia adds a standard title bar's height to the minimum it gives Windows, which this window draws itself
        var (width, height) = (screen.WorkingArea.Width / screen.Scaling, screen.WorkingArea.Height / screen.Scaling - 40);
        if (width >= MinWidth && height >= MinHeight) return false;
        (MinWidth, MinHeight) = (Math.Min(MinWidth, width), Math.Min(MinHeight, height));
        return true;
    }

    WindowBounds? ReadBounds() => WindowPlacement.Read(hwnd);
}
