using System.Diagnostics;
using System.IO;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;

namespace KiriVoice;
public partial class MainWindow
{
    private readonly List<string> _pendingAttachments = new();
    private readonly HashSet<string> _temporaryAttachments = new(StringComparer.OrdinalIgnoreCase);
    private bool _sendingMessage;

    private void AttachFile_Click(object sender, RoutedEventArgs e)
    {
        var picker = new OpenFileDialog { Title = "Выбрать фото или файл", Filter = "Все файлы|*.*", CheckFileExists = true, Multiselect = true };
        if (picker.ShowDialog(this) != true) return;
        foreach (var file in picker.FileNames) SetPendingAttachment(file);
    }

    private void AddClipboardScreenshot(BitmapSource? clipboardImage = null)
    {
        try
        {
            var image = clipboardImage ?? GetClipboardImage();
            if (image == null)
            {
                StatusText.Text = "В буфере обмена не найдено изображение. Сделай скриншот через Win+Shift+S и нажми Ctrl+V.";
                return;
            }

            var directory = Path.Combine(Path.GetTempPath(), "KIRI Voice", "Screenshots");
            Directory.CreateDirectory(directory);
            var path = Path.Combine(directory, $"Screenshot_{DateTime.Now:yyyyMMdd_HHmmss_fff}.png");
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(image));
            using (var stream = File.Create(path))
                encoder.Save(stream);

            _temporaryAttachments.Add(path);
            SetPendingAttachment(path);
            StatusText.Text = "Скриншот прикреплён. Нажми «Отправить».";
        }
        catch (Exception ex)
        {
            StatusText.Text = "Не удалось прикрепить скриншот: " + ex.Message;
        }
    }

    private static BitmapSource? GetClipboardImage()
    {
        IDataObject? clipboardData = null;
        for (var attempt = 0; attempt < 4; attempt++)
        {
            try
            {
                clipboardData = Clipboard.GetDataObject();
                break;
            }
            catch (System.Runtime.InteropServices.COMException)
            {
                if (attempt == 3) return null;
                System.Threading.Thread.Sleep(50);
            }
            catch (InvalidOperationException)
            {
                if (attempt == 3) return null;
                System.Threading.Thread.Sleep(50);
            }
        }

        if (clipboardData != null)
        {
            string[] formats;
            try { formats = clipboardData.GetFormats(true); }
            catch { formats = Array.Empty<string>(); }

            var preferredFormats = new[]
            {
                "PNG", "image/png", DataFormats.Bitmap, DataFormats.Dib, "DeviceIndependentBitmapV5"
            };

            foreach (var preferred in preferredFormats)
            {
                var format = formats.FirstOrDefault(item =>
                    string.Equals(item, preferred, StringComparison.OrdinalIgnoreCase));
                if (format == null) continue;

                try
                {
                    var value = clipboardData.GetData(format, true);
                    if (value is BitmapSource bitmapSource)
                        return FreezeClipboardImage(bitmapSource);

                    if (value is System.Drawing.Bitmap drawingBitmap)
                    {
                        using var png = new MemoryStream();
                        drawingBitmap.Save(png, System.Drawing.Imaging.ImageFormat.Png);
                        var decoded = DecodeClipboardImage(png.ToArray());
                        if (decoded != null) return decoded;
                    }

                    if (value is byte[] bytes)
                    {
                        var decoded = DecodeClipboardImage(bytes);
                        if (decoded != null) return decoded;
                    }

                    if (value is MemoryStream memory)
                    {
                        var decoded = DecodeClipboardImage(memory.ToArray());
                        if (decoded != null) return decoded;
                    }

                    if (value is Stream stream)
                    {
                        using var copy = new MemoryStream();
                        stream.CopyTo(copy);
                        var decoded = DecodeClipboardImage(copy.ToArray());
                        if (decoded != null) return decoded;
                    }
                }
                catch { }
            }
        }

        // WPF's native image conversion is a final fallback for clipboard providers
        // that expose a DIB/DIBV5 format but do not expose PNG bytes.
        try
        {
            var fallback = Clipboard.GetImage();
            return fallback == null ? null : FreezeClipboardImage(fallback);
        }
        catch { return null; }
    }

    private static BitmapSource? DecodeClipboardImage(byte[] bytes)
    {
        if (bytes.Length == 0) return null;
        try
        {
            using var stream = new MemoryStream(bytes, false);
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.StreamSource = stream;
            bitmap.EndInit();
            bitmap.Freeze();
            return bitmap;
        }
        catch { return null; }
    }

    private static BitmapSource FreezeClipboardImage(BitmapSource image)
    {
        if (image.IsFrozen) return image;
        var clone = image.Clone();
        clone.Freeze();
        return clone;
    }

    private void DeleteTemporaryAttachment(string path)
    {
        if (!_temporaryAttachments.Remove(path)) return;
        try { File.Delete(path); } catch { }
    }

    private void ChatAttachment_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = !_sendingMessage && e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void ChatAttachment_Drop(object sender, DragEventArgs e)
    {
        e.Handled = true;
        if (_sendingMessage) return;
        if (e.Data.GetData(DataFormats.FileDrop) is string[] files)
        {
            foreach (var file in files.Where(File.Exists)) SetPendingAttachment(file);
        }
    }

    private void SetPendingAttachment(string path)
    {
        if (_sendingMessage) return;
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists) return;
            if (!_pendingAttachments.Contains(info.FullName, StringComparer.OrdinalIgnoreCase))
                _pendingAttachments.Add(info.FullName);
            RefreshAttachmentPreviews();
        }
        catch (Exception ex) { StatusText.Text = "Не удалось прикрепить файл: " + ex.Message; }
    }

    private void RefreshAttachmentPreviews()
    {
        AttachmentPreviewPanel.Children.Clear();
        foreach (var path in _pendingAttachments)
        {
            var tile = new StackPanel { Width = 145, Margin = new Thickness(4) };
            var preview = LoadAttachmentImage(path);
            if (preview != null)
                tile.Children.Add(new Image { Source = preview, Height = 65, Stretch = Stretch.Uniform });
            else
                tile.Children.Add(new TextBlock { Text = "Файл", Foreground = Brushes.LightGray });
            tile.Children.Add(new TextBlock { Text = Path.GetFileName(path), Foreground = Brushes.White, TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = path });
            var fileSize = new FileInfo(path).Length;
            tile.Children.Add(new TextBlock { Text = FormatFileSize(fileSize), Foreground = Brushes.LightGray, FontSize = 11, Margin = new Thickness(0, 2, 0, 4) });
            var remove = new Button { Content = "✕ Убрать", IsEnabled = !_sendingMessage };
            remove.Click += (_, _) => { if (!_sendingMessage) { _pendingAttachments.Remove(path); DeleteTemporaryAttachment(path); RefreshAttachmentPreviews(); } };
            tile.Children.Add(remove);
            AttachmentPreviewPanel.Children.Add(new Border { Background = new SolidColorBrush(Color.FromRgb(43,47,57)), CornerRadius = new CornerRadius(8), Padding = new Thickness(5), Margin = new Thickness(3), Child = tile });
        }
        AttachmentPreviewScroller.Visibility = _pendingAttachments.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private void ChatInput_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        var pressedKey = e.Key == Key.System ? e.SystemKey : e.Key;
        if (pressedKey == Key.V && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
        {
            var clipboardImage = GetClipboardImage();
            if (clipboardImage != null)
            {
                e.Handled = true;
                AddClipboardScreenshot(clipboardImage);
                return;
            }
            // If the clipboard contains text rather than an image, let the TextBox
            // handle the standard Ctrl+V paste normally.
        }

        if (pressedKey == Key.Enter && !Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))
        { e.Handled = true; SendChatButton_Click(sender, new RoutedEventArgs()); }
    }


    private void EmojiButton_Click(object sender, RoutedEventArgs e)
    {
        var popup = new ContextMenu { PlacementTarget = EmojiButton, Placement = System.Windows.Controls.Primitives.PlacementMode.Top };
        var groups = new[] { "😀 😃 😄 😁 😆 😅 😂 🙂 🙃 😉 😊 😍 🥰 😎 🤔 😭 😡", "❤️ 🧡 💛 💚 💙 💜 🖤 🤍 💔 💕 💯 🔥", "👍 👎 👏 🙌 🤝 🙏 💪 🎉 🥳 🤩", "🐱 🐶 🐼 🦊 🐸 🐵 🐧 🦄", "🍕 🍔 🍟 🍩 🍪 🍓 🍒 ☕ 🍰" };
        foreach (var group in groups)
        {
            var row = new MenuItem { Header = group };
            foreach (var emoji in group.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                var item = new MenuItem { Header = emoji, FontSize = 18 };
                item.Click += (_, _) => { ChatInputBox.Text += emoji; ChatInputBox.Focus(); ChatInputBox.CaretIndex = ChatInputBox.Text.Length; };
                row.Items.Add(item);
            }
            popup.Items.Add(row);
        }
        popup.IsOpen = true;
    }

    private async void SendChatButton_Click(object sender, RoutedEventArgs e)
    {
        if (_sendingMessage) return;
        var message = ChatInputBox.Text.Trim();
        var files = _pendingAttachments.ToArray();
        if (message.Length == 0 && files.Length == 0) return;
        if (message.Length > 4000) { StatusText.Text = "Максимум 4000 символов в сообщении."; return; }

        if (files.Length > 0 &&
            (_relaySocket?.State != WebSocketState.Open ||
             string.IsNullOrWhiteSpace(_roomConversationId) ||
             !string.Equals(_activeConversationId, _roomConversationId, StringComparison.OrdinalIgnoreCase)))
        {
            StatusText.Text = "Файлы можно отправлять только в чате текущего голосового звонка.";
            return;
        }

        if (message.Length > 0 && string.IsNullOrWhiteSpace(_activeConversationId))
        {
            StatusText.Text = "Сначала выбери друга или групповой чат.";
            return;
        }

        _sendingMessage = true;
        RefreshAttachmentPreviews();
        SendMessageButton.IsEnabled = AttachFileButton.IsEnabled = ChatInputBox.IsEnabled = false;
        try
        {
            if (message.Length > 0)
            {
                await SendCurrentChatMessageAsync(message);
                ChatInputBox.Clear();
            }

            foreach (var file in files)
            {
                await SendFileOfferAsync(file);
                _pendingAttachments.Remove(file);
                DeleteTemporaryAttachment(file);
                RefreshAttachmentPreviews();
            }
        }
        catch (Exception ex) { StatusText.Text = "Не удалось отправить: " + ex.Message; }
        finally
        {
            _sendingMessage = false;
            RefreshAttachmentPreviews();
            SetChatInputEnabled(!string.IsNullOrWhiteSpace(_activeConversationId));
        }
    }

    private static string FormatFileSize(long bytes) => bytes >= 1024L * 1024 * 1024 ? $"{bytes / 1073741824d:0.##} ГБ" : bytes >= 1024 * 1024 ? $"{bytes / 1048576d:0.##} МБ" : $"{bytes / 1024d:0.##} КБ";
    private static BitmapImage? LoadAttachmentImage(string path)
    {
        if (!new[] { ".png", ".jpg", ".jpeg", ".jfif", ".gif", ".bmp" }.Contains(Path.GetExtension(path).ToLowerInvariant())) return null;
        try
        {
            using var stream = File.OpenRead(path);
            var image = new BitmapImage();
            image.BeginInit(); image.CacheOption = BitmapCacheOption.OnLoad;
            image.DecodePixelWidth = 480; image.StreamSource = stream; image.EndInit(); image.Freeze();
            return image;
        }
        catch { return null; }
    }

    private void AddAttachmentMessage(string sender, AttachmentStore.SavedFile file)
    {
        var stack = new StackPanel();
        stack.Children.Add(new TextBlock { Text = _participantNames.GetValueOrDefault(sender, sender), Foreground = Brushes.LightSteelBlue, FontSize = 11 });
        var preview = LoadAttachmentImage(file.Path);
        if (preview != null) stack.Children.Add(new Image { Source = preview, MaxHeight = 240, MaxWidth = 400, Stretch = Stretch.Uniform, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 6, 0, 6) });
        stack.Children.Add(new TextBlock { Text = $"{file.Name} · {FormatFileSize(file.Size)}", TextWrapping = TextWrapping.Wrap, Foreground = Brushes.White });
        var show = new Button { Content = "Показать в папке", HorizontalAlignment = HorizontalAlignment.Left, Padding = new Thickness(10, 5, 10, 5), Margin = new Thickness(0, 6, 0, 0) };
        show.Click += (_, _) => ShowDownloads(File.Exists(file.Path) ? file.Path : null);
        stack.Children.Add(show);
        ChatMessagesPanel.Children.Add(new Border { Child = stack, Background = new SolidColorBrush(Color.FromRgb(43, 47, 57)), CornerRadius = new CornerRadius(10), Padding = new Thickness(12), Margin = new Thickness(0, 0, 0, 8) });
        ChatScrollViewer.ScrollToEnd();
    }

    private void ShowDownloads(string? path = null)
    {
        try
        {
            Directory.CreateDirectory(AttachmentStore.DownloadDirectory);
            var process = new ProcessStartInfo("explorer.exe") { UseShellExecute = false };
            if (path == null) process.ArgumentList.Add(AttachmentStore.DownloadDirectory);
            else { process.ArgumentList.Add("/select,"); process.ArgumentList.Add(path); }
            Process.Start(process);
        }
        catch (Exception ex) { MessageBox.Show(this, "Не удалось открыть папку: " + ex.Message, "Хранилище"); }
    }

    private TabItem CreateStorageTab()
    {
        var panel = new StackPanel { Margin = new Thickness(16) };
        panel.Children.Add(new TextBlock { Text = "Фото и файлы", FontWeight = FontWeights.Bold, Foreground = Brushes.White });
        panel.Children.Add(new TextBlock { Text = AttachmentStore.DownloadDirectory, TextWrapping = TextWrapping.Wrap, Foreground = Brushes.LightGray, Margin = new Thickness(0, 10, 0, 10) });
        panel.Children.Add(new TextBlock { Text = "Полученные файлы сохраняются здесь. Отправленные файлы остаются на исходном компьютере и передаются напрямую только после нажатия «Скачать». Лимита размера нет. Если места на диске недостаточно, файл не скачивается.", TextWrapping = TextWrapping.Wrap, Foreground = Brushes.LightGray });
        var open = new Button { Content = "Показать локальные файлы", Padding = new Thickness(12, 8, 12, 8), Margin = new Thickness(0, 12, 0, 0) };
        open.Click += (_, _) => ShowDownloads();
        panel.Children.Add(open);
        return new TabItem { Header = "Хранилище", Content = panel };
    }
}