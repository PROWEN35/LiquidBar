using System;
using System.Globalization;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;

namespace LiquidBar;

/// <summary>Island tab: the date and month, the weather, a focus timer and CPU / memory.</summary>
internal sealed class NotchDashboard
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(8) };
    private static readonly FontFamily Symbols = new("Segoe UI Symbol");

    private readonly Grid _view = new();
    private readonly TextBlock _day = NotchUi.Label("", 19, 1, bold: true);
    private readonly TextBlock _date = NotchUi.Label("", 12, 0.7);
    private readonly UniformGrid _month = new() { Columns = 7, Rows = 7, Margin = new Thickness(0, 6, 0, 0) };
    private readonly TextBlock _wIcon = new() { FontFamily = Symbols, FontSize = 30, Text = "…" };
    private readonly TextBlock _wTemp = NotchUi.Label("--°", 26, 1, bold: true);
    private readonly TextBlock _wText = NotchUi.Label("Weather", 12, 0.8);
    private readonly TextBlock _wRange = NotchUi.Label("", 11.5, 0.65);
    private readonly TextBlock _wPlace = NotchUi.Label("", 11.5, 0.65);
    private readonly TextBlock _timer = NotchUi.Label("25:00", 28, 1, bold: true);
    private readonly TextBlock _timerGlyph = NotchUi.Glyph("", 13);
    private readonly Border _cpu = new(), _mem = new();
    private readonly TextBlock _cpuText = NotchUi.Label("", 11, 0.7), _memText = NotchUi.Label("", 11, 0.7);
    private readonly DispatcherTimer _tick = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly Brush _accent;
    private DateTime _weatherAt = DateTime.MinValue;
    private int _monthShown = -1;

    // Focus timer (25 minutes, keeps running when the island closes).
    private static readonly TimeSpan FocusLength = TimeSpan.FromMinutes(25);
    private TimeSpan _left = FocusLength;
    private DateTime? _runningSince;
    private readonly DispatcherTimer _focus = new() { Interval = TimeSpan.FromMilliseconds(500) };

    // CPU deltas, separate from the widgets' sampler.
    private ulong _lastIdle, _lastTotal;

    public NotchPage Page { get; }

    public NotchDashboard(Brush accent)
    {
        _accent = accent;
        _view.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(168) });
        _view.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _view.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(150) });

        var cal = new StackPanel();
        cal.Children.Add(_day);
        cal.Children.Add(_date);
        cal.Children.Add(_month);
        _view.Children.Add(cal);

        var weather = NotchUi.Tile(new StackPanel(), null, 16, new Thickness(12, 8, 12, 8));
        weather.Margin = new Thickness(10, 2, 10, 0);
        weather.VerticalAlignment = VerticalAlignment.Top;
        var ws = (StackPanel)weather.Child;
        var top = new StackPanel { Orientation = Orientation.Horizontal };
        _wIcon.Margin = new Thickness(0, 0, 8, 0);
        _wIcon.VerticalAlignment = VerticalAlignment.Center;
        top.Children.Add(_wIcon);
        top.Children.Add(_wTemp);
        ws.Children.Add(top);
        ws.Children.Add(_wText);
        ws.Children.Add(_wRange);
        ws.Children.Add(_wPlace);
        Grid.SetColumn(weather, 1);
        _view.Children.Add(weather);

        var right = new StackPanel();
        right.Children.Add(NotchUi.Label("Focus", 11.5, 0.65));
        var timerRow = new DockPanel();
        var controls = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        controls.Children.Add(NotchUi.IconButton(_timerGlyph, 28, ToggleFocus, filled: true));
        controls.Children.Add(NotchUi.IconButton("", 12, 28, ResetFocus));
        DockPanel.SetDock(controls, Dock.Right);
        timerRow.Children.Add(controls);
        timerRow.Children.Add(_timer);
        right.Children.Add(timerRow);
        right.Children.Add(Meter("CPU", _cpu, _cpuText));
        right.Children.Add(Meter("Memory", _mem, _memText));
        Grid.SetColumn(right, 2);
        _view.Children.Add(right);

        _tick.Tick += (_, _) => Refresh();
        _focus.Tick += (_, _) => ShowFocus();
        Page = new NotchPage
        {
            Glyph = "", Name = "Today", View = _view, Width = 500,
            Height = () => 150,
            Shown = () => { Refresh(); _tick.Start(); },
            Hidden = () => _tick.Stop(),
        };
    }

    private UIElement Meter(string name, Border fill, TextBlock value)
    {
        var col = new StackPanel { Margin = new Thickness(0, 8, 0, 0) };
        var head = new DockPanel();
        DockPanel.SetDock(value, Dock.Right);
        head.Children.Add(value);
        head.Children.Add(NotchUi.Label(name, 11, 0.7));
        col.Children.Add(head);
        var track = new Grid { Height = 5, Margin = new Thickness(0, 3, 0, 0) };
        track.Children.Add(new Border { CornerRadius = new CornerRadius(2.5), Background = NotchUi.Dim(0x30) });
        fill.CornerRadius = new CornerRadius(2.5);
        fill.Background = _accent;
        fill.HorizontalAlignment = HorizontalAlignment.Left;
        track.Children.Add(fill);
        col.Children.Add(track);
        return col;
    }

    private void Refresh()
    {
        var now = DateTime.Now;
        _day.Text = now.ToString("dddd");
        _date.Text = now.ToString("d MMMM yyyy");
        if (_monthShown != now.Day) { _monthShown = now.Day; BuildMonth(now); }
        Stats();
        ShowFocus();
        if ((DateTime.UtcNow - _weatherAt).TotalMinutes > 20) { _weatherAt = DateTime.UtcNow; _ = LoadWeather(); }
    }

    private void BuildMonth(DateTime now)
    {
        _month.Children.Clear();
        var culture = CultureInfo.CurrentCulture;
        int first = (int)culture.DateTimeFormat.FirstDayOfWeek;
        for (int i = 0; i < 7; i++)
        {
            var d = culture.DateTimeFormat.AbbreviatedDayNames[(first + i) % 7];
            _month.Children.Add(new TextBlock { Text = d[..Math.Min(2, d.Length)], FontSize = 9.5, Opacity = 0.5, TextAlignment = TextAlignment.Center });
        }
        var start = new DateTime(now.Year, now.Month, 1);
        int offset = ((int)start.DayOfWeek - first + 7) % 7;
        int days = DateTime.DaysInMonth(now.Year, now.Month);
        for (int cell = 0; cell < 42; cell++)
        {
            int day = cell - offset + 1;
            var t = new TextBlock { FontSize = 10, TextAlignment = TextAlignment.Center, Text = day >= 1 && day <= days ? day.ToString() : "" };
            if (day == now.Day)
            {
                _month.Children.Add(new Border { CornerRadius = new CornerRadius(7), Background = _accent, Child = new TextBlock { Text = day.ToString(), FontSize = 10, FontWeight = FontWeights.SemiBold, Foreground = Brushes.Black, TextAlignment = TextAlignment.Center } });
                continue;
            }
            t.Opacity = 0.85;
            _month.Children.Add(t);
        }
        _month.Rows = 7;
        _month.Height = 7 * 14.5;
    }

    private void Stats()
    {
        double cpu = 0;
        if (Native.GetSystemTimes(out var idle, out var kernel, out var user))
        {
            ulong total = kernel.Value + user.Value;
            ulong dIdle = idle.Value - _lastIdle, dTotal = total - _lastTotal;
            if (_lastTotal != 0 && dTotal > 0) cpu = Math.Clamp(100.0 * (dTotal - dIdle) / dTotal, 0, 100);
            _lastIdle = idle.Value; _lastTotal = total;
        }
        var mem = new Native.MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<Native.MEMORYSTATUSEX>() };
        Native.GlobalMemoryStatusEx(ref mem);
        _cpu.Width = Math.Max(5, cpu / 100 * 150);
        _cpuText.Text = $"{cpu:0}%";
        _mem.Width = Math.Max(5, mem.dwMemoryLoad / 100.0 * 150);
        _memText.Text = $"{(mem.ullTotalPhys - mem.ullAvailPhys) / 1e9:0.0} GB";
    }

    private void ToggleFocus()
    {
        if (_runningSince is DateTime since) { _left -= DateTime.UtcNow - since; _runningSince = null; _focus.Stop(); }
        else { if (_left <= TimeSpan.Zero) _left = FocusLength; _runningSince = DateTime.UtcNow; _focus.Start(); }
        ShowFocus();
    }

    private void ResetFocus()
    {
        _runningSince = null; _focus.Stop(); _left = FocusLength;
        ShowFocus();
    }

    private void ShowFocus()
    {
        var left = _runningSince is DateTime since ? _left - (DateTime.UtcNow - since) : _left;
        if (left <= TimeSpan.Zero && _runningSince != null)
        {
            _runningSince = null; _focus.Stop(); _left = TimeSpan.Zero; left = TimeSpan.Zero;
            System.Media.SystemSounds.Asterisk.Play();
        }
        _timer.Text = $"{(int)left.TotalMinutes:00}:{left.Seconds:00}";
        _timerGlyph.Text = _runningSince != null ? "" : "";
    }

    /// <summary>Same free services the weather widget uses: rough location from the IP, then Open-Meteo.</summary>
    private async Task LoadWeather()
    {
        try
        {
            using var geo = JsonDocument.Parse(await Http.GetStringAsync("https://get.geojs.io/v1/ip/geo.json"));
            var g = geo.RootElement;
            string lat = g.GetProperty("latitude").GetString() ?? "0", lon = g.GetProperty("longitude").GetString() ?? "0";
            string city = g.TryGetProperty("city", out var c) ? c.GetString() ?? "" : "";
            bool metric = RegionInfo.CurrentRegion.IsMetric;
            string url = $"https://api.open-meteo.com/v1/forecast?latitude={lat}&longitude={lon}&current=temperature_2m,weather_code,is_day" +
                         $"&daily=temperature_2m_max,temperature_2m_min&forecast_days=1&timezone=auto{(metric ? "" : "&temperature_unit=fahrenheit")}";
            using var wx = JsonDocument.Parse(await Http.GetStringAsync(url));
            var cur = wx.RootElement.GetProperty("current");
            double temp = cur.GetProperty("temperature_2m").GetDouble();
            int code = cur.GetProperty("weather_code").GetInt32();
            bool day = cur.GetProperty("is_day").GetInt32() == 1;
            var daily = wx.RootElement.GetProperty("daily");
            double hi = daily.GetProperty("temperature_2m_max")[0].GetDouble(), lo = daily.GetProperty("temperature_2m_min")[0].GetDouble();
            var (icon, text) = Describe(code, day);
            _wIcon.Text = icon;
            _wTemp.Text = $"{temp:0}°";
            _wText.Text = text;
            _wRange.Text = $"H {hi:0}°  L {lo:0}°";
            _wPlace.Text = city;
        }
        catch (Exception)
        {
            _wText.Text = "Weather unavailable";
            _weatherAt = DateTime.UtcNow.AddMinutes(-17);   // try again in a few minutes
        }
    }

    private static (string Icon, string Text) Describe(int code, bool day) => code switch
    {
        0 => (day ? "☀" : "☾", "Clear"),
        1 or 2 => (day ? "⛅" : "☁", code == 1 ? "Mostly clear" : "Partly cloudy"),
        3 => ("☁", "Cloudy"),
        45 or 48 => ("☁", "Fog"),
        >= 51 and <= 67 => ("☂", code < 61 ? "Drizzle" : "Rain"),
        >= 71 and <= 77 => ("❄", "Snow"),
        >= 80 and <= 82 => ("☂", "Showers"),
        85 or 86 => ("❄", "Snow showers"),
        >= 95 => ("⚡", "Thunderstorm"),
        _ => ("☁", "Weather"),
    };
}
