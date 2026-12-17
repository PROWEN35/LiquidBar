using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace LiquidBar;

/// <summary>Island tab: master volume plus a slider for every app playing sound.</summary>
internal sealed class NotchMixer
{
    private const int MaxApps = 5;
    private const double RowH = 38;

    private readonly StackPanel _view = new();
    private readonly StackPanel _rows = new();
    private readonly NotchSlider _master;
    private readonly TextBlock _masterPct = NotchUi.Label("", 12, 0.7);
    private readonly TextBlock _masterGlyph = NotchUi.Glyph("", 15);
    private readonly DispatcherTimer _refresh = new() { Interval = TimeSpan.FromMilliseconds(700) };
    private readonly Dictionary<string, (NotchSlider Slider, Border Level, TextBlock Mute, AudioApp App)> _live = new();
    private readonly Brush _accent;
    private int _count = -1;

    public NotchPage Page { get; }

    public NotchMixer(Brush accent)
    {
        _accent = accent;
        _master = new NotchSlider(accent);
        _master.ValueChanged += v => { AudioVolume.Set((float)v); ShowMaster(); };

        var head = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
        var mute = NotchUi.IconButton(_masterGlyph, 30, () => { AudioVolume.SetMute(!AudioVolume.GetMute()); ShowMaster(); });
        DockPanel.SetDock(mute, Dock.Left);
        head.Children.Add(mute);
        _masterPct.Width = 40; _masterPct.TextAlignment = TextAlignment.Right;
        DockPanel.SetDock(_masterPct, Dock.Right);
        head.Children.Add(_masterPct);
        var masterCol = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 4, 0) };
        masterCol.Children.Add(NotchUi.Label("Volume", 12.5, 0.85, bold: true));
        masterCol.Children.Add(_master);
        head.Children.Add(masterCol);
        _view.Children.Add(head);
        _view.Children.Add(_rows);

        _refresh.Tick += (_, _) => Refresh();
        Page = new NotchPage
        {
            Glyph = "", Name = "Mixer", View = _view,
            Height = () => 52 + Math.Max(1, _count) * RowH,
            Shown = () => { Refresh(); _refresh.Start(); },
            Hidden = () => _refresh.Stop(),
        };
    }

    private void ShowMaster()
    {
        float v = AudioVolume.Get();
        bool muted = AudioVolume.GetMute();
        _master.Value = Math.Max(0, v);
        _masterPct.Text = v < 0 ? "" : $"{Math.Round(v * 100)}%";
        _masterGlyph.Text = muted || v == 0 ? "" : v < 0.34 ? "" : v < 0.67 ? "" : "";
    }

    private void Refresh()
    {
        ShowMaster();
        var apps = AudioSessions.List().Where(a => a.Key != "system").Take(MaxApps).ToList();
        var keys = apps.Select(a => a.Key).ToList();
        bool same = _count >= 0 && keys.SequenceEqual(_live.Keys);
        if (!same)
        {
            _rows.Children.Clear();
            _live.Clear();
            foreach (var a in apps) _rows.Children.Add(Row(a));
            if (apps.Count == 0)
                _rows.Children.Add(new TextBlock { Text = "No apps are playing sound", Opacity = 0.6, FontSize = 12.5, Margin = new Thickness(4, 10, 0, 0) });
            _count = apps.Count;
        }
        foreach (var a in apps)
        {
            if (!_live.TryGetValue(a.Key, out var r)) continue;
            r.App.Volumes.Clear(); r.App.Volumes.AddRange(a.Volumes);
            r.Slider.Value = a.Volume;
            r.Mute.Text = a.Muted ? "" : "";
            r.Level.Width = 4 + Math.Clamp(a.Peak, 0, 1) * 40;
            r.Level.Opacity = a.Muted ? 0.2 : 0.9;
        }
    }

    private UIElement Row(AudioApp app)
    {
        var row = new DockPanel { Height = RowH };
        var icon = new Border { Width = 26, Height = 26, CornerRadius = new CornerRadius(7), Background = NotchUi.Dim(0x18), Margin = new Thickness(2, 0, 10, 0) };
        icon.Child = app.Icon != null
            ? new Image { Source = app.Icon, Width = 20, Height = 20 }
            : NotchUi.Glyph("", 13);
        DockPanel.SetDock(icon, Dock.Left);
        row.Children.Add(icon);

        var muteGlyph = NotchUi.Glyph(app.Muted ? "" : "", 12);
        var mute = NotchUi.IconButton(muteGlyph, 26, () => { AudioSessions.SetMute(app, !app.Muted); muteGlyph.Text = app.Muted ? "" : ""; });
        DockPanel.SetDock(mute, Dock.Right);
        row.Children.Add(mute);

        var col = new Grid { VerticalAlignment = VerticalAlignment.Center };
        col.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        col.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var top = new DockPanel();
        var level = new Border { Height = 3, CornerRadius = new CornerRadius(1.5), Background = _accent, Width = 4, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
        DockPanel.SetDock(level, Dock.Right);
        top.Children.Add(level);
        top.Children.Add(NotchUi.Label(app.Name, 12, 0.85));
        col.Children.Add(top);
        var slider = new NotchSlider(_accent) { Value = app.Volume, Margin = new Thickness(0, 1, 6, 0) };
        slider.ValueChanged += v => AudioSessions.SetVolume(app, (float)v);
        Grid.SetRow(slider, 1);
        col.Children.Add(slider);
        row.Children.Add(col);

        _live[app.Key] = (slider, level, muteGlyph, app);
        return row;
    }
}
