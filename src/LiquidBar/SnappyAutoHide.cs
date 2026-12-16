using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;

namespace LiquidBar;

/// <summary>
/// Makes Windows' auto-hide taskbar quick to get out of the way. Windows waits about half a
/// second after the mouse leaves before it starts sliding the bar down, and it keeps the bar up
/// for as long as the taskbar itself has focus (after clicking an app's icon to minimize it,
/// say), so the bar often sticks. Here:
///  - the moment the mouse leaves the bar, Explorer is asked to run its hide check right away
///    (its own rules still apply, so open menus and flyouts keep the bar up);
///  - if the bar is only being held up because the taskbar has focus, focus goes back to the
///    window on top.
/// Also turns Windows auto-hide on and off for the "Auto-hide the taskbar" switch, remembering
/// how it was so it can be put back.
/// </summary>
internal sealed class SnappyAutoHide
{
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out Native.POINT p);
    [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(Native.POINT p);
    [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);
    [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr hwnd, uint cmd);
    [DllImport("user32.dll")] private static extern IntPtr GetTopWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern void keybd_event(byte vk, byte scan, uint flags, UIntPtr extra);

    private const uint WM_TIMER = 0x0113;
    private const uint ABM_SETSTATE = 10;
    // Explorer's own timer that decides whether an auto-hide bar should stay up or slide away.
    private static readonly IntPtr HideCheckTimer = new(2);

    private readonly Dictionary<IntPtr, long> _lastOver = new();
    private readonly HashSet<IntPtr> _hovering = new();
    private readonly HashSet<IntPtr> _handedBack = new();
    private readonly uint _ownPid = (uint)Environment.ProcessId;

    public static bool IsOn() => TaskbarEngine.IsAutoHideEnabled();

    public static void Set(bool on)
    {
        var tb = Native.FindWindow("Shell_TrayWnd", null);
        var data = new Native.APPBARDATA
        {
            cbSize = Marshal.SizeOf<Native.APPBARDATA>(),
            hWnd = tb,
            lParam = new IntPtr(on ? (int)Native.ABS_AUTOHIDE : 0),
        };
        Native.SHAppBarMessage(ABM_SETSTATE, ref data);
    }

    /// <summary>Brings Windows auto-hide in line with the switch (and puts it back when it's off).</summary>
    public static void ApplySetting()
    {
        var s = SettingsStore.Current;
        if (s.AutoHideTaskbar)
        {
            if (s.AutoHideRestore == null) { s.AutoHideRestore = IsOn(); SettingsStore.Save(); }
            if (!IsOn()) Set(true);
        }
        else RestoreOriginal();
    }

    /// <summary>Puts Windows auto-hide back the way it was before the switch turned it on.</summary>
    public static void RestoreOriginal()
    {
        var s = SettingsStore.Current;
        if (s.AutoHideRestore is not bool was) return;
        if (IsOn() != was) Set(was);
        s.AutoHideRestore = null;
        SettingsStore.Save();
    }

    /// <summary>Called every ~30 ms while auto-hide is on.</summary>
    public void Tick(IntPtr taskbar, Native.RECT bar, Native.RECT home, bool shown)
    {
        if (!GetCursorPos(out var cur)) return;
        long now = Environment.TickCount64;

        if (IsOverBar(cur, taskbar, bar, home))
        {
            _lastOver[taskbar] = now;
            _hovering.Add(taskbar);
            _handedBack.Remove(taskbar);
            return;
        }
        if (!shown || !_lastOver.TryGetValue(taskbar, out var last)) return;

        // Just left: ask Explorer to decide now instead of in half a second. Only once per
        // leave: poking it repeatedly restarts its countdown and the bar never goes.
        if (_hovering.Contains(taskbar))
        {
            if (now - last < 40) return;
            _hovering.Remove(taskbar);
            Native.PostMessage(taskbar, WM_TIMER, HideCheckTimer, IntPtr.Zero);
        }

        // Still up a moment later because the taskbar has focus: give focus back.
        if (!_handedBack.Contains(taskbar) && now - last > 250 && now - last < 4000
            && Native.GetForegroundWindow() == taskbar && !MenuOpen())
        {
            _handedBack.Add(taskbar);
            HandFocusBack();
            Native.PostMessage(taskbar, WM_TIMER, HideCheckTimer, IntPtr.Zero);
        }
    }

    /// <summary>Over the bar, its edge sliver, or anything Explorer has popped up (jump lists, menus).</summary>
    private bool IsOverBar(Native.POINT cur, IntPtr taskbar, Native.RECT bar, Native.RECT home)
    {
        bool inBar = cur.X >= bar.Left && cur.X < bar.Right && cur.Y >= bar.Top - 2 && cur.Y < bar.Bottom;
        if (inBar && cur.X >= home.Left && cur.X < home.Right && cur.Y >= home.Top && cur.Y < home.Bottom) return true;
        var under = GetAncestor(WindowFromPoint(cur), 2 /* GA_ROOT */);
        if (under == IntPtr.Zero) return false;
        if (ClassOf(under) == "#32768") return true;
        Native.GetWindowThreadProcessId(taskbar, out var explorer);
        Native.GetWindowThreadProcessId(under, out var pid);
        return pid == explorer && under != Native.GetShellWindow() && ClassOf(under) is not ("Progman" or "WorkerW");
    }

    private static bool MenuOpen()
    {
        var m = Native.FindWindow("#32768", null);
        return m != IntPtr.Zero && Native.IsWindowVisible(m);
    }

    private void HandFocusBack()
    {
        var target = TopAppWindow();
        if (target == IntPtr.Zero) target = Native.GetShellWindow();
        if (target == IntPtr.Zero) return;
        // Windows only lets the process that had the last input move focus; a tap of an unused
        // key (VK 0xFC, no meaning) makes that us without disturbing the app that gets focus.
        keybd_event(0xFC, 0, 0, UIntPtr.Zero);
        keybd_event(0xFC, 0, 2 /* KEYUP */, UIntPtr.Zero);
        if (!Native.SetForegroundWindow(target))
        {
            // Fallback: an Alt tap is the classic way through the focus lock.
            keybd_event(0x12, 0, 0, UIntPtr.Zero);
            keybd_event(0x12, 0, 2, UIntPtr.Zero);
            Native.SetForegroundWindow(target);
        }
    }

    /// <summary>The highest normal app window in z-order (not ours, not the shell).</summary>
    private IntPtr TopAppWindow()
    {
        for (var h = GetTopWindow(IntPtr.Zero); h != IntPtr.Zero; h = GetWindow(h, 2 /* GW_HWNDNEXT */))
        {
            if (!Native.IsWindowVisible(h) || Native.IsIconic(h)) continue;
            long ex = (long)Native.GetWindowLongPtr(h, -20 /* GWL_EXSTYLE */);
            if ((ex & 0x80 /* WS_EX_TOOLWINDOW */) != 0 || (ex & 0x08000000 /* WS_EX_NOACTIVATE */) != 0) continue;
            if (Native.DwmGetWindowAttribute(h, 14 /* DWMWA_CLOAKED */, out int cloaked, 4) == 0 && cloaked != 0) continue;
            Native.GetWindowThreadProcessId(h, out var pid);
            if (pid == _ownPid) continue;
            var cls = ClassOf(h);
            if (cls is "Shell_TrayWnd" or "Shell_SecondaryTrayWnd" or "Progman" or "WorkerW" or "#32768") continue;
            if (!Native.GetWindowRect(h, out var r) || r.Width < 40 || r.Height < 40) continue;
            return h;
        }
        return IntPtr.Zero;
    }

    private static string ClassOf(IntPtr h)
    {
        var sb = new StringBuilder(64);
        Native.GetClassName(h, sb, sb.Capacity);
        return sb.ToString();
    }
}
