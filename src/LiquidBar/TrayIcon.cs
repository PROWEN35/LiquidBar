using System;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;

namespace LiquidBar;

internal sealed class TrayIcon : IDisposable
{
    private readonly NotifyIcon _icon;
    private readonly ContextMenuStrip _menu;

    private static readonly (TaskbarMode Mode, string Label)[] Modes =
    {
        (TaskbarMode.LiquidGlass, "Liquid Glass"),
        (TaskbarMode.Acrylic, "Acrylic"),
        (TaskbarMode.Blur, "Blur"),
        (TaskbarMode.Clear, "Transparent"),
        (TaskbarMode.Normal, "Normal (Windows default)"),
    };

    public TrayIcon()
    {
        _menu = new ContextMenuStrip { ShowImageMargin = false };
        _menu.Opening += (_, _) => Build();
        _icon = new NotifyIcon
        {
            Icon = Icon.ExtractAssociatedIcon(Environment.ProcessPath!) ?? SystemIcons.Application,
            Text = "LiquidBar",
            Visible = true,
            ContextMenuStrip = _menu,
        };
        _icon.MouseClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left) App.ShowSettings();
        };
        Build();
    }

    public void Refresh() => Build();

    private void Build()
    {
        _menu.Items.Clear();
        _menu.Items.Add("LiquidBar settings…", null, (_, _) => App.ShowSettings());
        _menu.Items.Add(new ToolStripSeparator());

        foreach (var (mode, label) in Modes)
        {
            var item = new ToolStripMenuItem(label) { Checked = SettingsStore.Current.Mode == mode };
            item.Click += (_, _) =>
            {
                SettingsStore.Current.Mode = mode;
                App.SettingsChanged();
            };
            _menu.Items.Add(item);
        }

        _menu.Items.Add(new ToolStripSeparator());
        var widgets = new ToolStripMenuItem("Widgets");
        var installed = App.Widgets.Installed();
        foreach (var m in installed)
        {
            var id = m.Id;
            var item = new ToolStripMenuItem(m.Name) { Checked = App.Widgets.IsShown(id) };
            item.Click += async (_, _) =>
            {
                if (App.Widgets.IsShown(id)) App.Widgets.Hide(id);
                else await App.Widgets.ShowAsync(id);
            };
            widgets.DropDownItems.Add(item);
        }
        if (!installed.Any()) widgets.DropDownItems.Add(new ToolStripMenuItem("No widgets installed") { Enabled = false });
        widgets.DropDownItems.Add(new ToolStripSeparator());
        widgets.DropDownItems.Add("Manage widgets…", null, (_, _) => App.ShowSettings("widgets"));
        _menu.Items.Add(widgets);

        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add("Exit (restore taskbar)", null, (_, _) => App.Exit());
    }

    public void Dispose()
    {
        _icon.Visible = false;
        _icon.Dispose();
        _menu.Dispose();
    }
}
