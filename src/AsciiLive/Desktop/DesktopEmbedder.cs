using System.Diagnostics;
using static AsciiLive.Desktop.NativeMethods;

namespace AsciiLive.Desktop;

public enum EmbedMode
{
    /// <summary>Layout erkennen und passend einbetten.</summary>
    Auto,
    /// <summary>Windows 10 und Windows 11 bis 23H2: Kind des WorkerW hinter den Symbolen.</summary>
    Classic,
    /// <summary>Windows 11 24H2+: Kind von Progman, direkt unter SHELLDLL_DefView.</summary>
    Raised,
    /// <summary>Wie Raised, zusätzlich WS_EX_LAYERED (hilft auf manchen Builds).</summary>
    RaisedLayered,
    /// <summary>Keine Einbettung – normales Fenster zum Testen.</summary>
    Window,
}

/// <summary>Wohin ein Wallpaper-Fenster gehängt wird.</summary>
public sealed record DesktopTarget(IntPtr Parent, IntPtr InsertAfter, bool Raised, bool Layered, string Description);

/// <summary>
/// Hängt Fenster hinter die Desktop-Symbole. Das funktioniert über die undokumentierte
/// Nachricht 0x052C an "Progman", nach der Explorer ein eigenes WorkerW-Fenster für das
/// Hintergrundbild anlegt. Es gibt zwei Shell-Layouts:
///
///  Klassisch (Win10, Win11 ≤ 23H2)          Windows 11 24H2+
///  ─────────────────────────────           ─────────────────────────
///  WorkerW                                  Progman
///   └─ SHELLDLL_DefView (Symbole)            ├─ SHELLDLL_DefView (Symbole)
///  WorkerW  ← hier hinein                    ├─ [unser Fenster]  ← hier, unter DefView
///  Progman                                   └─ WorkerW
/// </summary>
public static class DesktopEmbedder
{
    public static DesktopTarget? Find(EmbedMode mode)
    {
        if (mode == EmbedMode.Window) return null;

        var progman = FindWindow("Progman", null);
        if (progman == IntPtr.Zero)
        {
            Debug.WriteLine("Progman nicht gefunden (läuft Explorer?)");
            return null;
        }

        // Explorer bitten, das WorkerW anzulegen. Zwei Varianten sind im Umlauf; beide sind harmlos.
        SendMessageTimeout(progman, WM_SPAWN_WORKER, new IntPtr(0xD), new IntPtr(0x1), SMTO_NORMAL, 1000, out _);
        SendMessageTimeout(progman, WM_SPAWN_WORKER, IntPtr.Zero, IntPtr.Zero, SMTO_NORMAL, 1000, out _);

        var defViewInProgman = FindWindowEx(progman, IntPtr.Zero, "SHELLDLL_DefView", null);
        bool raisedLayout = defViewInProgman != IntPtr.Zero && FindWindowEx(progman, IntPtr.Zero, "WorkerW", null) != IntPtr.Zero;

        if (mode is EmbedMode.Raised or EmbedMode.RaisedLayered || (mode == EmbedMode.Auto && raisedLayout))
        {
            if (defViewInProgman != IntPtr.Zero)
                return new DesktopTarget(progman, defViewInProgman, true, mode == EmbedMode.RaisedLayered,
                    "Windows 11 24H2+ (Progman, unter SHELLDLL_DefView)");
        }

        // Klassisch: Fenster mit SHELLDLL_DefView suchen, das nächste WorkerW danach ist unseres.
        IntPtr workerW = IntPtr.Zero;
        EnumWindows((top, _) =>
        {
            var dv = FindWindowEx(top, IntPtr.Zero, "SHELLDLL_DefView", null);
            if (dv != IntPtr.Zero)
            {
                var w = FindWindowEx(IntPtr.Zero, top, "WorkerW", null);
                if (w != IntPtr.Zero) workerW = w;
            }
            return true;
        }, IntPtr.Zero);

        if (workerW != IntPtr.Zero)
            return new DesktopTarget(workerW, HWND_TOP, false, false, "Klassisch (WorkerW hinter den Symbolen)");

        // Letzter Ausweg: unten in Progman.
        if (defViewInProgman != IntPtr.Zero)
            return new DesktopTarget(progman, defViewInProgman, true, false, "Fallback (Progman)");
        return new DesktopTarget(progman, HWND_BOTTOM, false, false, "Fallback (Progman, unten)");
    }

    /// <summary>
    /// Macht aus einem Top-Level-Fenster ein Kindfenster des Desktops und legt es auf die
    /// angegebenen Bildschirmkoordinaten (physische Pixel).
    /// </summary>
    public static bool Attach(IntPtr hwnd, DesktopTarget target, Rectangle screenBounds)
    {
        if (!IsWindow(hwnd) || !IsWindow(target.Parent))
            return false;

        var style = GetStyle(hwnd, GWL_STYLE);
        var newStyle = (style & ~(WS_POPUP | WS_CAPTION | WS_THICKFRAME | WS_SYSMENU | WS_MINIMIZEBOX | WS_MAXIMIZEBOX))
                       | WS_CHILD | WS_VISIBLE | WS_CLIPSIBLINGS | WS_CLIPCHILDREN;
        if (newStyle != style) SetStyle(hwnd, GWL_STYLE, newStyle);

        var ex = GetStyle(hwnd, GWL_EXSTYLE);
        var newEx = (ex & ~WS_EX_APPWINDOW) | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE;
        if (target.Layered) newEx |= WS_EX_LAYERED;
        if (newEx != ex) SetStyle(hwnd, GWL_EXSTYLE, newEx);
        if (target.Layered) SetLayeredWindowAttributes(hwnd, 0, 255, LWA_ALPHA);

        if (GetParent(hwnd) != target.Parent &&
            SetParent(hwnd, target.Parent) == IntPtr.Zero && GetParent(hwnd) != target.Parent)
            return false;

        Reposition(hwnd, target, screenBounds);
        return GetParent(hwnd) == target.Parent;
    }

    /// <summary>Prüft, ob das Ziel-Elternfenster (und bei Raised auch SHELLDLL_DefView) noch gültig und sichtbar ist.</summary>
    public static bool IsTargetValid(DesktopTarget? target) =>
        target != null &&
        IsWindow(target.Parent) &&
        IsWindowVisible(target.Parent) &&
        (!target.Raised || (IsWindow(target.InsertAfter) && GetParent(target.InsertAfter) == target.Parent));

    public static void Reposition(IntPtr hwnd, DesktopTarget target, Rectangle screenBounds)
    {
        // Bildschirmkoordinaten → Client-Koordinaten des Elternfensters (kann bei mehreren Monitoren negativ sein)
        var pt = new POINT { X = screenBounds.X, Y = screenBounds.Y };
        MapWindowPoints(IntPtr.Zero, target.Parent, ref pt, 1);
        SetWindowPos(hwnd, target.InsertAfter, pt.X, pt.Y, screenBounds.Width, screenBounds.Height,
            SWP_NOACTIVATE | SWP_SHOWWINDOW | SWP_FRAMECHANGED);
    }

    /// <summary>
    /// Prüft, ob die Einbettung noch intakt ist (Explorer kann neu starten oder beim Wechsel
    /// virtueller Desktops WorkerW verstecken bzw. vor unser Fenster schieben).
    /// </summary>
    public static bool IsAlive(IntPtr hwnd, DesktopTarget target)
    {
        if (!IsWindow(target.Parent) || !IsWindow(hwnd) || GetParent(hwnd) != target.Parent)
            return false;
        if (!IsWindowVisible(target.Parent) || !IsWindowVisible(hwnd))
            return false;
        if (target.Raised)
        {
            // Direkt unter SHELLDLL_DefView prüfen; bei mehreren Monitoren liegen unsere eigenen
            // Wallpaper-Fenster hintereinander. Sobald WorkerW (oder ein fremdes Fenster) davor rutscht -> false.
            var ownPid = (uint)Environment.ProcessId;
            var next = GetWindow(target.InsertAfter, GW_HWNDNEXT);
            while (next != IntPtr.Zero && next != hwnd)
            {
                GetWindowThreadProcessId(next, out var pid);
                if (pid != ownPid) return false;
                next = GetWindow(next, GW_HWNDNEXT);
            }
            if (next != hwnd) return false;
        }
        return true;
    }

    /// <summary>
    /// Setzt das aktuelle Windows-Hintergrundbild erneut, damit Explorer neu zeichnet
    /// (sonst bleibt nach dem Beenden evtl. das letzte Bild des Live-Wallpapers stehen).
    /// </summary>
    public static void RefreshSystemWallpaper()
    {
        try
        {
            var sb = new System.Text.StringBuilder(1024);
            SystemParametersInfo(SPI_GETDESKWALLPAPER, (uint)sb.Capacity, sb, 0);
            SystemParametersInfo(SPI_SETDESKWALLPAPER, 0, sb.ToString(), SPIF_SENDCHANGE);
        }
        catch (Exception ex)
        {
            Debug.WriteLine("Wallpaper-Refresh fehlgeschlagen: " + ex.Message);
        }
    }
}
