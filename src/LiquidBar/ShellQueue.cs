using System;
using System.Collections.Generic;
using System.Threading;

namespace LiquidBar;

/// <summary>
/// Runs calls into Explorer's taskbar windows (SetWindowRgn, the accent) on a worker thread.
/// While Explorer slides an auto-hidden taskbar in or out, its UI thread stops answering for
/// about a quarter of a second, and those calls wait for it. Made on our UI thread they froze
/// the glass layer for the whole slide, so the bar came up bare black.
/// Calls are keyed by window and kind; a newer call replaces one that has not run yet.
/// </summary>
internal static class ShellQueue
{
    private static readonly object Gate = new();
    private static readonly Dictionary<(IntPtr, string), Action> Pending = new();
    private static readonly Queue<(IntPtr, string)> Order = new();
    private static readonly AutoResetEvent Wake = new(false);
    private static int _running;

    static ShellQueue()
    {
        new Thread(Run) { IsBackground = true, Name = "LiquidBar shell calls" }.Start();
    }

    public static void Post(IntPtr hwnd, string kind, Action call)
    {
        lock (Gate)
        {
            var key = (hwnd, kind);
            if (!Pending.ContainsKey(key)) Order.Enqueue(key);
            Pending[key] = call;
        }
        Wake.Set();
    }

    /// <summary>Drops calls that have not run yet (before putting the taskbar back to stock).</summary>
    public static void Cancel()
    {
        lock (Gate) { Pending.Clear(); Order.Clear(); }
    }

    /// <summary>Waits up to <paramref name="ms"/> for queued calls to finish.</summary>
    public static void Flush(int ms)
    {
        long end = Environment.TickCount64 + ms;
        while (Environment.TickCount64 < end)
        {
            lock (Gate) { if (Order.Count == 0 && Volatile.Read(ref _running) == 0) return; }
            Thread.Sleep(5);
        }
    }

    private static void Run()
    {
        while (true)
        {
            Wake.WaitOne();
            while (true)
            {
                Action? call;
                lock (Gate)
                {
                    if (Order.Count == 0) break;
                    var key = Order.Dequeue();
                    if (!Pending.Remove(key, out call)) continue;
                    _running = 1;
                }
                try { call(); }
                catch (Exception ex) { App.Log(ex); }
                finally { Volatile.Write(ref _running, 0); }
            }
        }
    }
}
