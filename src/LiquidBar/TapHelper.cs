using System;
using System.IO;
using System.Security.Cryptography;

namespace LiquidBar;

/// <summary>
/// Windows 11 draws a solid XAML rectangle over the taskbar, hiding accent effects.
/// LiquidBarTAP.dll is loaded into explorer.exe through the XAML diagnostics API
/// and fades that rectangle out. This class loads it and sends it commands.
/// </summary>
internal static class TapHelper
{
    private const uint WM_LB_SETHIDDEN = 0x8000 + 1; // WM_APP + 1

    public static bool IsWindows11 => Environment.OSVersion.Version.Build >= 22000;

    public static string? LastError { get; private set; }

    private static IntPtr FindTapWindow() =>
        Native.FindWindowEx(Native.HWND_MESSAGE, IntPtr.Zero, "LiquidBarTAPWnd", null);

    public static bool IsLoaded => FindTapWindow() != IntPtr.Zero;

    public static bool EnsureLoaded()
    {
        if (IsLoaded) return true;
        try
        {
            var tray = Native.FindWindow("Shell_TrayWnd", null);
            if (tray == IntPtr.Zero) { LastError = "Taskbar not found"; return false; }
            Native.GetWindowThreadProcessId(tray, out uint pid);

            var source = Path.Combine(AppContext.BaseDirectory, "LiquidBarTAP.dll");
            if (!File.Exists(source)) { LastError = "LiquidBarTAP.dll is missing"; return false; }

            // Explorer keeps the DLL locked until it restarts, so load a content-hashed
            // copy. Updates and uninstalls of the app folder then never hit a locked file.
            string hash;
            using (var stream = File.OpenRead(source))
                hash = Convert.ToHexString(SHA256.HashData(stream))[..12];
            var dir = Path.Combine(SettingsStore.LocalDir, "tap");
            Directory.CreateDirectory(dir);
            var target = Path.Combine(dir, $"LiquidBarTAP-{hash}.dll");
            if (!File.Exists(target)) File.Copy(source, target);

            int hr = Native.LiquidBarInject(pid, target);
            if (hr < 0) { LastError = $"InitializeXamlDiagnosticsEx failed (0x{hr:X8})"; return false; }
            LastError = null;
            return true;
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            return false;
        }
    }

    public static void SetBackgroundHidden(bool hidden)
    {
        var wnd = FindTapWindow();
        if (wnd != IntPtr.Zero)
            Native.PostMessage(wnd, WM_LB_SETHIDDEN, new IntPtr(hidden ? 1 : 0), IntPtr.Zero);
    }
}
