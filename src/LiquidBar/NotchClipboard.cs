using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace LiquidBar;

/// <summary>
/// Island tab: the last few things you copied, one click to copy again. Kept in memory only and
/// never written to disk; anything a password manager marks as private is skipped.
/// </summary>
internal sealed class NotchClipboard
{
    private sealed record Item(string? Text, BitmapSource? Image, DateTime At);

    private const int Keep = 20, Show = 5;
    private const double RowH = 38;
    private readonly List<Item> _items = new();
    private readonly StackPanel _view = new();
    private readonly StackPanel _list = new();
    private readonly ScrollViewer _scroll;
    private bool _ignoreNext;

    public NotchPage Page { get; }

    public NotchClipboard()
    {
        var head = new DockPanel { Margin = new Thickness(2, 0, 0, 6) };
        var clear = NotchUi.Tile(NotchUi.Label("Clear", 11.5, 0.85), () => { _items.Clear(); Render(); }, 9, new Thickness(10, 3, 10, 3));
        DockPanel.SetDock(clear, Dock.Right);
        head.Children.Add(clear);
        head.Children.Add(NotchUi.Label("Clipboard", 12.5, 0.85, bold: true));
        _view.Children.Add(head);
        _scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Hidden, Content = _list, MaxHeight = Show * RowH };
        _view.Children.Add(_scroll);
        Render();
        Page = new NotchPage
        {
            Glyph = "", Name = "Clipboard", View = _view,
            Height = () => 30 + Math.Clamp(_items.Count, 1, Show) * RowH,
        };
    }

    /// <summary>Called on WM_CLIPBOARDUPDATE.</summary>
    public void Changed()
    {
        if (_ignoreNext) { _ignoreNext = false; return; }
        try
        {
            var data = Clipboard.GetDataObject();
            if (data == null) return;
            var formats = data.GetFormats(false);
            // Password managers and private apps ask to be left out of clipboard history.
            if (formats.Contains("ExcludeClipboardContentFromMonitorProcessing") || formats.Contains("Clipboard Viewer Ignore")) return;
            if (formats.Contains("CanIncludeInClipboardHistory") && data.GetData("CanIncludeInClipboardHistory") is System.IO.MemoryStream ms
                && ms.Length >= 4 && BitConverter.ToInt32(ms.ToArray(), 0) == 0) return;

            Item? item = null;
            if (data.GetDataPresent(DataFormats.UnicodeText) && data.GetData(DataFormats.UnicodeText) is string text && !string.IsNullOrWhiteSpace(text))
                item = new Item(text.Length > 4000 ? text[..4000] : text, null, DateTime.Now);
            else if (data.GetDataPresent(DataFormats.Bitmap) && Clipboard.GetImage() is BitmapSource img)
            {
                var copy = new WriteableBitmap(img);
                copy.Freeze();
                item = new Item(null, copy, DateTime.Now);
            }
            if (item == null) return;
            _items.RemoveAll(i => i.Text != null && i.Text == item.Text);
            _items.Insert(0, item);
            if (_items.Count > Keep) _items.RemoveRange(Keep, _items.Count - Keep);
            // Images are kept full size so they copy back exactly; hold only a few.
            var images = _items.Where(i => i.Image != null).Skip(3).ToList();
            foreach (var old in images) _items.Remove(old);
            Render();
        }
        catch { /* another app is holding the clipboard */ }
    }

    private void Render()
    {
        _list.Children.Clear();
        if (_items.Count == 0)
        {
            _list.Children.Add(new TextBlock { Text = "Copy something and it shows up here", Opacity = 0.6, FontSize = 12.5, Margin = new Thickness(4, 10, 0, 0) });
            return;
        }
        foreach (var item in _items)
        {
            UIElement content;
            if (item.Image != null)
            {
                var row = new StackPanel { Orientation = Orientation.Horizontal };
                row.Children.Add(new Border { CornerRadius = new CornerRadius(4), ClipToBounds = true, Child = new Image { Source = item.Image, Height = 22, Stretch = Stretch.Uniform }, Margin = new Thickness(0, 0, 8, 0) });
                row.Children.Add(NotchUi.Label($"Image  {item.Image.PixelWidth}×{item.Image.PixelHeight}", 12.5, 0.85));
                content = row;
            }
            else
            {
                var line = item.Text!.Replace("\r", " ").Replace("\n", " ").Replace("\t", " ").Trim();
                content = NotchUi.Label(line, 12.5, 0.92);
            }
            var tile = NotchUi.Tile(content, () => Restore(item), 10, new Thickness(10, 0, 10, 0));
            tile.Height = RowH - 4;
            tile.Margin = new Thickness(0, 0, 0, 4);
            _list.Children.Add(tile);
        }
        _scroll.ScrollToTop();
    }

    private void Restore(Item item)
    {
        try
        {
            _ignoreNext = true;
            if (item.Text != null) Clipboard.SetText(item.Text);
            else if (item.Image != null) Clipboard.SetImage(item.Image);
            _items.Remove(item);
            _items.Insert(0, item);
            Render();
        }
        catch { _ignoreNext = false; }
    }
}
