using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;

namespace LiquidBar;

public partial class SettingsWindow : Window
{
    private bool _loading;

    private sealed record WidgetRow(string Id, string Name, string Meta, string Description, bool IsShown)
    {
        public string Glyph => Id switch
        {
            "clock" => "",
            "calendar" => "",
            "notes" => "",
            "weather" => "",
            "system-monitor" => "",
            "conky" => "",
            "now-playing" => "",
            _ => "",
        };
    }

    public SettingsWindow()
    {
        InitializeComponent();
        ApplySystemAccent();
        var version = Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "1.0.0";
        VersionText.Text = $"Version {version}";
        AboutText.Text = $"Version {version} · Glass taskbar styles and desktop widgets for Windows · MIT License";
        try
        {
            using var icon = System.Drawing.Icon.ExtractAssociatedIcon(Environment.ProcessPath!);
            if (icon != null)
                AppIcon.Source = Imaging.CreateBitmapSourceFromHIcon(icon.Handle, Int32Rect.Empty,
                    System.Windows.Media.Imaging.BitmapSizeOptions.FromEmptyOptions());
        }
        catch { }
        LoadValues();
        App.Widgets.Changed += RefreshWidgets;
        Closed += (_, _) => App.Widgets.Changed -= RefreshWidgets;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var hwnd = new WindowInteropHelper(this).Handle;
        int dark = 1;
        Native.DwmSetWindowAttribute(hwnd, Native.DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int));
        int caption = 0x00202020; // COLORREF: title bar blends into the page
        Native.DwmSetWindowAttribute(hwnd, 35 /* DWMWA_CAPTION_COLOR */, ref caption, sizeof(int));
    }

    /// <summary>Use the Windows accent colour (dark-theme variant), like built-in Settings.</summary>
    private void ApplySystemAccent()
    {
        try
        {
            var ui = new Windows.UI.ViewManagement.UISettings();
            var c = ui.GetColorValue(Windows.UI.ViewManagement.UIColorType.AccentLight2);
            Resources["Accent"] = new SolidColorBrush(Color.FromRgb(c.R, c.G, c.B));
        }
        catch { }
    }

    /// <summary>Debug only: render each page to PNG for design review.</summary>
    public async System.Threading.Tasks.Task RenderPagesAsync(string folder)
    {
        Directory.CreateDirectory(folder);
        foreach (var page in new[] { "taskbar", "widgets", "general" })
        {
            ShowPage(page);
            await System.Threading.Tasks.Task.Delay(700);
            UpdateLayout();
            var content = (FrameworkElement)Content;
            int w = (int)content.ActualWidth, h = (int)content.ActualHeight;
            var bmp = new System.Windows.Media.Imaging.RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
            var bg = new DrawingVisual();
            using (var dc = bg.RenderOpen()) dc.DrawRectangle(Background, null, new Rect(0, 0, w, h));
            bmp.Render(bg);
            bmp.Render(content);
            var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
            enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bmp));
            using var fs = File.Create(System.IO.Path.Combine(folder, $"settings-{page}.png"));
            enc.Save(fs);
        }
    }

    public void ShowPage(string page)
    {
        switch (page)
        {
            case "widgets": NavWidgets.IsChecked = true; break;
            case "general": NavGeneral.IsChecked = true; break;
            default: NavTaskbar.IsChecked = true; break;
        }
    }

    private void Nav_Checked(object sender, RoutedEventArgs e)
    {
        if (PageTaskbar == null) return;
        PageTaskbar.Visibility = NavTaskbar.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PageWidgets.Visibility = NavWidgets.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PageGeneral.Visibility = NavGeneral.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        if (NavWidgets.IsChecked == true) RefreshWidgets();
    }

    public void RefreshFromSettings() => LoadValues();

    private void LoadValues()
    {
        _loading = true;
        var s = SettingsStore.Current;
        foreach (var rb in ModePanel.Children.OfType<RadioButton>())
            rb.IsChecked = rb.Uid == s.Mode.ToString();
        foreach (var rb in ShapePanel.Children.OfType<RadioButton>())
            rb.IsChecked = (string)rb.Tag == s.Shape.ToString();
        foreach (var rb in BorderPanel.Children.OfType<RadioButton>())
            rb.IsChecked = (string)rb.Tag == s.Border.ToString();
        foreach (var rb in PullPanel.Children.OfType<RadioButton>())
            rb.IsChecked = (string)rb.Tag == s.PullLook.ToString();
        MarginSlider.Value = s.FloatMargin;
        RadiusSlider.Value = s.CornerRadius;
        MarginValue.Text = $"{s.FloatMargin}";
        RadiusValue.Text = $"{s.CornerRadius}";
        ShapeSliders.IsEnabled = s.Shape != TaskbarShape.Full;
        TintHex.Text = s.TintColor;
        TintSlider.Value = s.TintOpacity;
        TintValue.Text = $"{s.TintOpacity}%";
        UpdateTintPreview();
        SheenBox.IsChecked = s.Sheen;
        GlowBox.IsChecked = s.CursorGlow;
        MaxBox.IsChecked = s.SolidWhenMaximized;
        IslandBox.IsChecked = s.MusicIsland;
        NotchBox.IsChecked = s.TopNotch;
        NotchMaxBox.IsChecked = s.TopNotchHideMaximized;
        LoadPictureSurfaces();
        try
        {
            var clouds = System.IO.Path.Combine(TopNotch.BuiltInDir, "Clouds.jpg");
            if (System.IO.File.Exists(clouds))
            {
                var bi = new System.Windows.Media.Imaging.BitmapImage();
                bi.BeginInit(); bi.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad; bi.UriSource = new Uri(clouds); bi.DecodePixelWidth = 200; bi.EndInit();
                CloudsPreview.ImageSource = bi;
            }
        }
        catch { }
        foreach (var rb in SurfacePanel.Children.OfType<RadioButton>().Concat(PicturePanel.Children.OfType<RadioButton>()))
            rb.IsChecked = (string)rb.Tag == s.IslandSurface;
        IslandBlurSlider.Value = s.IslandBlur;
        foreach (var rb in GameStripPanel.Children.OfType<RadioButton>()) rb.IsChecked = (string)rb.Tag == s.GameStrip;
        foreach (var rb in GameStripPosPanel.Children.OfType<RadioButton>()) rb.IsChecked = (string)rb.Tag == s.GameStripPosition;
        UpdateFpsStatus();
        IslandBlurValue.Text = $"{s.IslandBlur}%";
        PhysicsBox.IsChecked = s.WindowPhysics;
        AutoHideBox.IsChecked = s.AutoHideTaskbar;
        MatchBox.IsChecked = s.MatchWallpaper;
        HelperBox.IsChecked = s.Win11Helper;
        HelperRow.Visibility = TapHelper.IsWindows11 ? Visibility.Visible : Visibility.Collapsed;
        StartupBox.IsChecked = StartupRegistration.IsEnabled;
        UpdateHelperStatus();
        RefreshWidgets();
        _loading = false;
    }

    private void UpdateHelperStatus()
    {
        if (!SettingsStore.Current.Win11Helper) HelperStatus.Text = "";
        else if (TapHelper.IsLoaded) HelperStatus.Text = "Status: active";
        else HelperStatus.Text = TapHelper.LastError != null ? $"Not loaded: {TapHelper.LastError}" : "Loading…";
    }

    private void UpdateTintPreview()
    {
        try
        {
            var c = (Color)ColorConverter.ConvertFromString(SettingsStore.Current.TintColor);
            TintPreview.Background = new SolidColorBrush(c);
        }
        catch { }
    }

    private void Mode_Checked(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        if (Enum.TryParse<TaskbarMode>(((RadioButton)sender).Uid, out var mode))
            App.SetMode(mode);
    }

    private void Shape_Checked(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        if (Enum.TryParse<TaskbarShape>((string)((RadioButton)sender).Tag, out var shape))
        {
            SettingsStore.Current.Shape = shape;
            ShapeSliders.IsEnabled = shape != TaskbarShape.Full;
            App.SettingsChanged();
        }
    }

    private void Pull_Checked(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        if (Enum.TryParse<PullLook>((string)((RadioButton)sender).Tag, out var look))
        {
            SettingsStore.Current.PullLook = look;
            App.SettingsChanged();
        }
    }

    /// <summary>One surface chip per picture in the island's surfaces folder.</summary>
    private void LoadPictureSurfaces()
    {
        foreach (var old in PicturePanel.Children.OfType<RadioButton>().ToList()) PicturePanel.Children.Remove(old);
        try
        {
            var dirs = new[] { TopNotch.BuiltInDir, TopNotch.SurfaceDir }.Where(System.IO.Directory.Exists);
            var files = dirs.SelectMany(System.IO.Directory.GetFiles)
                .GroupBy(f => System.IO.Path.GetFileName(f), StringComparer.OrdinalIgnoreCase).Select(g => g.Last())
                .Where(f => f.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
                .OrderBy(f => f).ToList();
            int at = 0;
            foreach (var f in files)
            {
                var rb = new RadioButton
                {
                    Style = (Style)FindResource("Segment"), GroupName = "surface",
                    Tag = "Picture:" + System.IO.Path.GetFileName(f), Content = System.IO.Path.GetFileNameWithoutExtension(f),
                    Margin = new Thickness(0, 0, 6, 6),
                };
                rb.Checked += Surface_Checked;
                PicturePanel.Children.Insert(at++, rb);
            }
        }
        catch (Exception ex) { App.Log(ex); }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern bool SystemParametersInfo(uint action, uint param, string value, uint flags);

    /// <summary>Makes the built-in clouds picture the Windows desktop wallpaper.</summary>
    private void UseWallpaper_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var src = System.IO.Path.Combine(TopNotch.BuiltInDir, "Clouds.jpg");
            var dir = System.IO.Path.Combine(SettingsStore.LocalDir, "wallpapers");
            System.IO.Directory.CreateDirectory(dir);
            var dst = System.IO.Path.Combine(dir, "Clouds.jpg");   // a stable copy Windows can keep using
            System.IO.File.Copy(src, dst, overwrite: true);
            bool ok = SystemParametersInfo(20 /* SPI_SETDESKWALLPAPER */, 0, dst, 0x01 | 0x02 /* UPDATEINIFILE | SENDCHANGE */);
            WallpaperStatus.Text = ok ? "Set as your desktop wallpaper. (Apps like Wallpaper Engine draw over it while they run.)" : "Windows did not accept the picture.";
        }
        catch (Exception ex) { App.Log(ex); WallpaperStatus.Text = "Could not set the wallpaper."; }
    }

    private void AddPicture_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog { Filter = "Pictures|*.jpg;*.jpeg;*.png", Title = "Pick a picture for the top island" };
        if (dlg.ShowDialog(this) != true) return;
        try
        {
            System.IO.Directory.CreateDirectory(TopNotch.SurfaceDir);
            var name = System.IO.Path.GetFileName(dlg.FileName);
            System.IO.File.Copy(dlg.FileName, System.IO.Path.Combine(TopNotch.SurfaceDir, name), overwrite: true);
            SettingsStore.Current.IslandSurface = "Picture:" + name;
            App.SettingsChanged();
            _loading = true;
            LoadPictureSurfaces();
        try
        {
            var clouds = System.IO.Path.Combine(TopNotch.BuiltInDir, "Clouds.jpg");
            if (System.IO.File.Exists(clouds))
            {
                var bi = new System.Windows.Media.Imaging.BitmapImage();
                bi.BeginInit(); bi.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad; bi.UriSource = new Uri(clouds); bi.DecodePixelWidth = 200; bi.EndInit();
                CloudsPreview.ImageSource = bi;
            }
        }
        catch { }
            foreach (var rb in SurfacePanel.Children.OfType<RadioButton>().Concat(PicturePanel.Children.OfType<RadioButton>()))
                rb.IsChecked = (string)rb.Tag == SettingsStore.Current.IslandSurface;
            _loading = false;
        }
        catch (Exception ex) { App.Log(ex); MessageBox.Show(this, "Could not add that picture.", "LiquidBar"); }
    }

    private void GameStrip_Checked(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        SettingsStore.Current.GameStrip = (string)((RadioButton)sender).Tag;
        SettingsStore.Save();
    }

    private void GameStripPos_Checked(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        SettingsStore.Current.GameStripPosition = (string)((RadioButton)sender).Tag;
        SettingsStore.Save();
    }

    private void UpdateFpsStatus()
    {
        bool member = new System.Security.Principal.WindowsPrincipal(System.Security.Principal.WindowsIdentity.GetCurrent())
            .IsInRole(new System.Security.Principal.SecurityIdentifier("S-1-5-32-559"));
        FpsStatusText.Text = member ? "Status: allowed" : "Status: not allowed yet";
        AllowFpsButton.IsEnabled = !member;
    }

    private void AllowFps_Click(object sender, RoutedEventArgs e)
    {
        if (FrameCounter.RequestPermission())
        {
            FpsStatusText.Text = "Added. Sign out of Windows and back in, then FPS shows up.";
            AllowFpsButton.IsEnabled = false;
        }
        else FpsStatusText.Text = "Not changed (the Windows prompt was cancelled or failed).";
    }

    private void Surface_Checked(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        SettingsStore.Current.IslandSurface = (string)((RadioButton)sender).Tag;
        App.SettingsChanged();
    }

    private void IslandBlur_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_loading || IslandBlurValue == null) return;
        SettingsStore.Current.IslandBlur = (int)e.NewValue;
        IslandBlurValue.Text = $"{(int)e.NewValue}%";
        SettingsStore.Save();
    }

    private void Border_Checked(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        if (Enum.TryParse<BorderStyle>((string)((RadioButton)sender).Tag, out var border))
        {
            SettingsStore.Current.Border = border;
            App.SettingsChanged();
        }
    }

    private void ShapeSlider_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (MarginValue == null || RadiusValue == null) return;
        MarginValue.Text = $"{(int)MarginSlider.Value}";
        RadiusValue.Text = $"{(int)RadiusSlider.Value}";
        if (_loading) return;
        SettingsStore.Current.FloatMargin = (int)MarginSlider.Value;
        SettingsStore.Current.CornerRadius = (int)RadiusSlider.Value;
        App.SettingsChanged();
    }

    private void Swatch_Click(object sender, RoutedEventArgs e)
    {
        SettingsStore.Current.TintColor = (string)((Button)sender).Tag;
        TintHex.Text = SettingsStore.Current.TintColor;
        if (SettingsStore.Current.TintOpacity == 0)
        {
            SettingsStore.Current.TintOpacity = 25;
            TintSlider.Value = 25;
        }
        UpdateTintPreview();
        App.SettingsChanged();
    }

    private void TintHex_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) TintHex_Commit(sender, e);
    }

    private void TintHex_Commit(object sender, RoutedEventArgs e)
    {
        var text = TintHex.Text.Trim();
        if (!text.StartsWith('#')) text = "#" + text;
        if (Regex.IsMatch(text, "^#[0-9a-fA-F]{6}$"))
        {
            SettingsStore.Current.TintColor = text.ToUpperInvariant();
            UpdateTintPreview();
            App.SettingsChanged();
        }
        TintHex.Text = SettingsStore.Current.TintColor;
    }

    private void TintSlider_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (TintValue == null) return;
        TintValue.Text = $"{(int)e.NewValue}%";
        if (_loading) return;
        SettingsStore.Current.TintOpacity = (int)e.NewValue;
        App.SettingsChanged();
    }

    private void Option_Click(object sender, RoutedEventArgs e)
    {
        var s = SettingsStore.Current;
        s.Sheen = SheenBox.IsChecked == true;
        s.CursorGlow = GlowBox.IsChecked == true;
        s.SolidWhenMaximized = MaxBox.IsChecked == true;
        s.MusicIsland = IslandBox.IsChecked == true;
        s.TopNotch = NotchBox.IsChecked == true;
        s.TopNotchHideMaximized = NotchMaxBox.IsChecked == true;
        s.WindowPhysics = PhysicsBox.IsChecked == true;
        s.AutoHideTaskbar = AutoHideBox.IsChecked == true;
        s.MatchWallpaper = MatchBox.IsChecked == true;
        bool helperWas = s.Win11Helper;
        s.Win11Helper = HelperBox.IsChecked == true;
        if (s.Win11Helper && !helperWas) TapHelper.EnsureLoaded();
        App.SettingsChanged();
        UpdateHelperStatus();
    }

    private void PreviewIsland_Click(object sender, RoutedEventArgs e) => App.PreviewIsland();

    private void Startup_Click(object sender, RoutedEventArgs e)
    {
        try { StartupRegistration.Set(StartupBox.IsChecked == true); }
        catch (Exception ex) { MessageBox.Show(ex.Message, "LiquidBar"); }
        StartupBox.IsChecked = StartupRegistration.IsEnabled;
    }

    // ---------- widgets ----------

    private void RefreshWidgets()
    {
        var installed = App.Widgets.Installed()
            .Select(m => new WidgetRow(m.Id, m.Name, $"{(string.IsNullOrEmpty(m.Author) ? "Unknown author" : m.Author)} · v{m.Version}",
                m.Description, App.Widgets.IsShown(m.Id)))
            .ToList();
        InstalledList.ItemsSource = installed;
        NoWidgets.Visibility = installed.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        var gallery = App.Widgets.Gallery()
            .Select(m => new WidgetRow(m.Id, m.Name, "", m.Description, false))
            .ToList();
        GalleryList.ItemsSource = gallery;
        GalleryHeader.Visibility = gallery.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private async void WidgetToggle_Click(object sender, RoutedEventArgs e)
    {
        var box = (CheckBox)sender;
        var id = (string)box.Tag;
        if (box.IsChecked == true) await App.Widgets.ShowAsync(id);
        else App.Widgets.Hide(id);
    }

    private void WidgetRemove_Click(object sender, RoutedEventArgs e)
    {
        var id = (string)((Button)sender).Tag;
        if (MessageBox.Show(this, $"Remove the \"{id}\" widget?", "LiquidBar", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
        {
            try { App.Widgets.Remove(id); }
            catch (Exception ex) { MessageBox.Show(this, ex.Message, "LiquidBar"); }
        }
    }

    private void GalleryInstall_Click(object sender, RoutedEventArgs e)
    {
        var id = (string)((Button)sender).Tag;
        App.Widgets.InstallFromGallery(id);
        _ = App.Widgets.ShowAsync(id);
    }

    private async void InstallZip_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Install widget pack",
            Filter = "Widget pack (*.zip)|*.zip",
        };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            var manifest = App.Widgets.InstallZip(dialog.FileName);
            await App.Widgets.ShowAsync(manifest.Id);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Could not install that widget pack.\n\n{ex.Message}", "LiquidBar",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void OpenWidgetsFolder_Click(object sender, RoutedEventArgs e)
    {
        Directory.CreateDirectory(WidgetManager.UserDir);
        Process.Start(new ProcessStartInfo(WidgetManager.UserDir) { UseShellExecute = true });
    }

    private void MakeOwn_Click(object sender, RoutedEventArgs e) =>
        Process.Start(new ProcessStartInfo(App.RepoUrl + "/blob/main/docs/WIDGETS.md") { UseShellExecute = true });

    private void GitHub_Click(object sender, RoutedEventArgs e) =>
        Process.Start(new ProcessStartInfo(App.RepoUrl) { UseShellExecute = true });

    private void Exit_Click(object sender, RoutedEventArgs e) => App.Exit();
}
