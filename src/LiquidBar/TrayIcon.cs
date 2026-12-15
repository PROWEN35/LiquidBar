using System;
using System.Drawing;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Markup;
using Forms = System.Windows.Forms;

namespace LiquidBar;

/// <summary>
/// Tray icon with a Windows 11-style menu (rounded, dark, Fluent glyphs) rendered in WPF.
/// The WinForms NotifyIcon is only used for the icon itself.
/// </summary>
internal sealed class TrayIcon : IDisposable
{
    private readonly Forms.NotifyIcon _icon;
    private readonly ResourceDictionary _styles;
    private Window? _owner;
    private ContextMenu? _menu;

    private static readonly (TaskbarMode Mode, string Label)[] Modes =
    {
        (TaskbarMode.LiquidGlass, "Liquid Glass"),
        (TaskbarMode.Acrylic, "Acrylic"),
        (TaskbarMode.Blur, "Blur"),
        (TaskbarMode.Clear, "Transparent"),
        (TaskbarMode.Normal, "Windows default"),
    };

    private const string StylesXaml = @"
<ResourceDictionary xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation'
                    xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml'>
  <FontFamily x:Key='Icons'>Segoe Fluent Icons, Segoe MDL2 Assets</FontFamily>

  <Style TargetType='ContextMenu'>
    <Setter Property='OverridesDefaultStyle' Value='True'/>
    <Setter Property='HasDropShadow' Value='False'/>
    <Setter Property='Foreground' Value='#FFFFFF'/>
    <Setter Property='FontFamily' Value='Segoe UI Variable Text, Segoe UI'/>
    <Setter Property='FontSize' Value='14'/>
    <Setter Property='Template'>
      <Setter.Value>
        <ControlTemplate TargetType='ContextMenu'>
          <Border Background='#2C2C2C' BorderBrush='#3F3F3F' BorderThickness='1' CornerRadius='8' Padding='4' Margin='0,0,14,14' MinWidth='236'>
            <Border.Effect><DropShadowEffect BlurRadius='14' ShadowDepth='4' Direction='270' Opacity='0.4'/></Border.Effect>
            <StackPanel IsItemsHost='True' KeyboardNavigation.DirectionalNavigation='Cycle'/>
          </Border>
        </ControlTemplate>
      </Setter.Value>
    </Setter>
  </Style>

  <Style x:Key='{x:Static MenuItem.SeparatorStyleKey}' TargetType='Separator'>
    <Setter Property='Template'>
      <Setter.Value>
        <ControlTemplate TargetType='Separator'>
          <Border Height='1' Background='#3F3F3F' Margin='-4,4'/>
        </ControlTemplate>
      </Setter.Value>
    </Setter>
  </Style>

  <Style TargetType='MenuItem'>
    <Setter Property='OverridesDefaultStyle' Value='True'/>
    <Setter Property='Foreground' Value='#FFFFFF'/>
    <Setter Property='Template'>
      <Setter.Value>
        <ControlTemplate TargetType='MenuItem'>
          <Border x:Name='bd' CornerRadius='4' Background='Transparent' Margin='0,1' Padding='8,0,12,0' Height='34'>
            <Grid>
              <Grid.ColumnDefinitions>
                <ColumnDefinition Width='30'/>
                <ColumnDefinition Width='*'/>
                <ColumnDefinition Width='Auto'/>
              </Grid.ColumnDefinitions>
              <TextBlock x:Name='glyph' Text='{TemplateBinding Tag}' FontFamily='{StaticResource Icons}' FontSize='15' VerticalAlignment='Center'/>
              <TextBlock x:Name='check' Text='&#xE73E;' FontFamily='{StaticResource Icons}' FontSize='13' VerticalAlignment='Center' Visibility='Hidden'/>
              <ContentPresenter Grid.Column='1' ContentSource='Header' VerticalAlignment='Center' RecognizesAccessKey='True'/>
              <TextBlock x:Name='arrow' Grid.Column='2' Text='&#xE76C;' FontFamily='{StaticResource Icons}' FontSize='10' Margin='20,0,0,0' VerticalAlignment='Center' Visibility='Collapsed'/>
              <Popup x:Name='PART_Popup' Placement='Right' HorizontalOffset='6' VerticalOffset='-5' AllowsTransparency='True' Focusable='False'
                     PopupAnimation='Fade' IsOpen='{Binding IsSubmenuOpen, RelativeSource={RelativeSource TemplatedParent}}'>
                <Border Background='#2C2C2C' BorderBrush='#3F3F3F' BorderThickness='1' CornerRadius='8' Padding='4' Margin='0,0,14,14' MinWidth='200'>
                  <Border.Effect><DropShadowEffect BlurRadius='14' ShadowDepth='4' Direction='270' Opacity='0.4'/></Border.Effect>
                  <StackPanel IsItemsHost='True' KeyboardNavigation.DirectionalNavigation='Cycle'/>
                </Border>
              </Popup>
            </Grid>
          </Border>
          <ControlTemplate.Triggers>
            <Trigger Property='IsHighlighted' Value='True'>
              <Setter TargetName='bd' Property='Background' Value='#383838'/>
            </Trigger>
            <Trigger Property='IsChecked' Value='True'>
              <Setter TargetName='check' Property='Visibility' Value='Visible'/>
              <Setter TargetName='glyph' Property='Visibility' Value='Hidden'/>
            </Trigger>
            <Trigger Property='Role' Value='SubmenuHeader'>
              <Setter TargetName='arrow' Property='Visibility' Value='Visible'/>
            </Trigger>
            <Trigger Property='IsEnabled' Value='False'>
              <Setter Property='Foreground' Value='#9D9D9D'/>
            </Trigger>
          </ControlTemplate.Triggers>
        </ControlTemplate>
      </Setter.Value>
    </Setter>
  </Style>
</ResourceDictionary>";

    public TrayIcon()
    {
        _styles = (ResourceDictionary)XamlReader.Parse(StylesXaml);
        _icon = new Forms.NotifyIcon
        {
            Icon = Icon.ExtractAssociatedIcon(Environment.ProcessPath!) ?? SystemIcons.Application,
            Text = "LiquidBar",
            Visible = true,
        };
        _icon.MouseUp += (_, e) =>
        {
            if (e.Button == Forms.MouseButtons.Left) App.ShowSettings();
            else if (e.Button == Forms.MouseButtons.Right) ShowMenu();
        };
    }

    public void Refresh()
    {
        // Menu is rebuilt each time it opens; nothing cached to refresh.
    }

    private static MenuItem Item(string header, string glyph, Action? onClick = null, bool? isChecked = null)
    {
        var item = new MenuItem { Header = header, Tag = glyph };
        if (isChecked.HasValue) item.IsChecked = isChecked.Value;
        if (onClick != null) item.Click += (_, _) => onClick();
        return item;
    }

    private ContextMenu Build()
    {
        var menu = new ContextMenu { Resources = _styles };
        var s = SettingsStore.Current;

        menu.Items.Add(Item("Settings", "", () => App.ShowSettings()));
        menu.Items.Add(new Separator());

        var style = Item("Taskbar style", "");
        foreach (var (mode, label) in Modes)
        {
            var m = mode;
            style.Items.Add(Item(label, "", () => { SettingsStore.Current.Mode = m; App.SettingsChanged(); }, s.Mode == mode));
        }
        menu.Items.Add(style);

        var widgets = Item("Widgets", "");
        var installed = App.Widgets.Installed();
        foreach (var w in installed)
        {
            var id = w.Id;
            widgets.Items.Add(Item(w.Name, "", async () =>
            {
                if (App.Widgets.IsShown(id)) App.Widgets.Hide(id);
                else await App.Widgets.ShowAsync(id);
            }, App.Widgets.IsShown(id)));
        }
        if (installed.Count == 0) widgets.Items.Add(new MenuItem { Header = "No widgets installed", IsEnabled = false });
        widgets.Items.Add(new Separator());
        widgets.Items.Add(Item("Manage widgets", "", () => App.ShowSettings("widgets")));
        menu.Items.Add(widgets);

        menu.Items.Add(Item("Music island", "", () =>
        {
            SettingsStore.Current.MusicIsland = !SettingsStore.Current.MusicIsland;
            App.SettingsChanged();
        }, s.MusicIsland));

        menu.Items.Add(new Separator());
        menu.Items.Add(Item("Exit", "", App.Exit));
        return menu;
    }

    private void ShowMenu()
    {
        // A context menu needs a foreground window to close correctly when you click elsewhere.
        _owner ??= new Window
        {
            WindowStyle = WindowStyle.None,
            AllowsTransparency = true,
            Background = System.Windows.Media.Brushes.Transparent,
            ShowInTaskbar = false,
            Topmost = true,
            Width = 1,
            Height = 1,
            Left = -100,
            Top = -100,
        };
        _owner.Show();
        _owner.Activate();
        Native.SetForegroundWindow(new WindowInteropHelper(_owner).Handle);

        if (_menu != null) _menu.IsOpen = false;
        _menu = Build();
        _menu.PlacementTarget = _owner;
        _menu.Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint;
        _menu.Closed += (_, _) => _owner?.Hide();
        _menu.IsOpen = true;
    }

    /// <summary>Debug only: open the menu and save it as a PNG.</summary>
    public async System.Threading.Tasks.Task DebugRenderAsync(string path)
    {
        ShowMenu();
        await System.Threading.Tasks.Task.Delay(800);
        if (_menu == null) return;
        int w = (int)Math.Ceiling(_menu.ActualWidth), h = (int)Math.Ceiling(_menu.ActualHeight);
        var bmp = new System.Windows.Media.Imaging.RenderTargetBitmap(w * 2, h * 2, 192, 192, System.Windows.Media.PixelFormats.Pbgra32);
        var bg = new System.Windows.Media.DrawingVisual();
        using (var dc = bg.RenderOpen())
            dc.DrawRectangle(new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x5A, 0x6E, 0x9A)), null, new Rect(0, 0, w, h));
        bmp.Render(bg);
        bmp.Render(_menu);
        var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
        enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bmp));
        using var fs = System.IO.File.Create(path);
        enc.Save(fs);
        _menu.IsOpen = false;
    }

    public void Dispose()
    {
        _icon.Visible = false;
        _icon.Dispose();
        _owner?.Close();
    }
}
