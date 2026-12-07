using System.Collections.Concurrent;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace KiriVoice;

public partial class MainWindow
{
    private sealed record P2PFileOffer(string Id, string Name, long Size, string Type);
    private sealed record P2PFileStart(string Id, string Name, long Size);
    private sealed record P2PFileError(string Id, string Message);
    private sealed record OutgoingP2PFile(string Path, string Name, long Size, string Type);

    private sealed class IncomingP2PFile : IDisposable
    {
        public required string Id { get; init; }
        public required string SenderId { get; init; }
        public required string Name { get; init; }
        public required long Size { get; init; }
        public required string PartialPath { get; init; }
        public required FileStream Stream { get; init; }
        public required IncrementalHash Hash { get; init; }
        public long Received { get; set; }
        public long LastUiReported { get; set; }
        public void Dispose()
        {
            Stream.Dispose();
            Hash.Dispose();
        }
    }

    private readonly ConcurrentDictionary<string, OutgoingP2PFile> _outgoingP2PFiles = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, IncomingP2PFile> _incomingP2PFiles = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _requestedP2PFiles = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Button> _p2pDownloadButtons = new(StringComparer.Ordinal);

    private async Task SendFileOfferAsync(string sourcePath)
    {
        var info = new FileInfo(sourcePath);
        if (!info.Exists) throw new FileNotFoundException("Исходный файл не найден.", sourcePath);

        var stablePath = info.FullName;
        if (_temporaryAttachments.Contains(info.FullName))
        {
            var copyName = AttachmentStore.NewPath(info.Name);
            using (var input = new FileStream(info.FullName, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var output = new FileStream(copyName, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                await input.CopyToAsync(output);
            stablePath = copyName;
            info = new FileInfo(stablePath);
        }

        var extension = Path.GetExtension(info.Name).TrimStart('.').ToUpperInvariant();
        var offer = new P2PFileOffer(Guid.NewGuid().ToString("N"), AttachmentStore.SafeName(info.Name),
            info.Length, string.IsNullOrWhiteSpace(extension) ? "FILE" : extension);
        _outgoingP2PFiles[offer.Id] = new OutgoingP2PFile(stablePath, offer.Name, offer.Size, offer.Type);

        await SendRoomTextAsync("FILE_OFFER|" + JsonSerializer.Serialize(offer));
        Dispatcher.Invoke(() => AddP2PFileOfferMessage(_friendCode, offer, true));
        StatusText.Text = $"Файл {offer.Name} опубликован в чате. Сам файл пока никуда не отправлялся.";
    }

    private void HandleP2PFileOffer(string senderId, string json)
    {
        try
        {
            var offer = JsonSerializer.Deserialize<P2PFileOffer>(json);
            if (offer == null || !Guid.TryParseExact(offer.Id, "N", out _) ||
                string.IsNullOrWhiteSpace(offer.Name) || offer.Name.Length > 120 ||
                offer.Size < 0 || string.IsNullOrEmpty(offer.Type) || offer.Type.Length > 16)
                return;

            Dispatcher.BeginInvoke(new Action(() => AddP2PFileOfferMessage(senderId, offer, false)));
        }
        catch (JsonException) { }
    }

    private void AddP2PFileOfferMessage(string senderId, P2PFileOffer offer, bool outgoing)
    {
        var stack = new StackPanel();
        stack.Children.Add(new TextBlock
        {
            Text = _participantNames.GetValueOrDefault(senderId, senderId == _friendCode ? _profileName : senderId),
            Foreground = Brushes.LightSteelBlue,
            FontSize = 11
        });

        var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 7, 0, 3) };
        row.Children.Add(new TextBlock
        {
            Text = "▤",
            FontSize = 28,
            Foreground = Brushes.LightSteelBlue,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 10, 0)
        });
        var details = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        details.Children.Add(new TextBlock
        {
            Text = offer.Name,
            Foreground = Brushes.White,
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap,
            MaxWidth = 340
        });
        details.Children.Add(new TextBlock
        {
            Text = $"{offer.Type} · {FormatFileSize(offer.Size)}",
            Foreground = Brushes.LightGray,
            FontSize = 11
        });
        row.Children.Add(details);
        stack.Children.Add(row);

        if (outgoing)
        {
            stack.Children.Add(new TextBlock
            {
                Text = "Файл доступен для прямого скачивания, пока вы в сети.",
                Foreground = Brushes.LightGray,
                FontSize = 11,
                Margin = new Thickness(0, 5, 0, 0)
            });
        }
        else
        {
            var download = new Button
            {
                Content = "↓ Скачать",
                HorizontalAlignment = HorizontalAlignment.Left,
                Padding = new Thickness(12, 5, 12, 5),
                Margin = new Thickness(0, 7, 0, 0)
            };
            download.Click += async (_, _) =>
            {
                download.IsEnabled = false;
                try
                {
                    if (_webrtc?.IsFileChannelOpen(senderId) != true)
                        throw new IOException("Прямое соединение с отправителем ещё не готово. Подожди немного и нажми «Скачать» ещё раз.");
                    _requestedP2PFiles[offer.Id] = senderId;
                    _p2pDownloadButtons[offer.Id] = download;
                    await _webrtc.SendFileDataAsync(senderId, MakeP2PFilePacket(1, Encoding.UTF8.GetBytes(offer.Id)));
                    download.Content = "Запрошено…";
                    StatusText.Text = $"Запрошен прямой файл {offer.Name}.";
                }
                catch (Exception ex)
                {
                    _requestedP2PFiles.TryRemove(offer.Id, out _);
                    _p2pDownloadButtons.TryRemove(offer.Id, out _);
                    download.IsEnabled = true;
                    download.Content = "↓ Скачать";
                    StatusText.Text = ex.Message;
                }
            };
            stack.Children.Add(download);
        }

        ChatMessagesPanel.Children.Add(new Border
        {
            Child = stack,
            Background = new SolidColorBrush(Color.FromRgb(43, 47, 57)),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(12),
            Margin = new Thickness(0, 0, 0, 8)
        });
        ChatScrollViewer.ScrollToEnd();
    }

    private static byte[] MakeP2PFilePacket(byte kind, byte[] payload)
    {
        var packet = new byte[payload.Length + 1];
        packet[0] = kind;
        Buffer.BlockCopy(payload, 0, packet, 1, payload.Length);
        return packet;
    }

    private void HandleP2PFileData(string remoteId, byte[] data)
    {
        if (data.Length < 1) return;
        try
        {
            switch (data[0])
            {
                case 1:
                {
                    var id = Encoding.UTF8.GetString(data, 1, data.Length - 1);
                    if (_outgoingP2PFiles.TryGetValue(id, out var file))
                        _ = Task.Run(() => SendP2PFileAsync(remoteId, id, file));
                    else
                        _ = SendP2PFileErrorAsync(remoteId, id, "Исходный файл больше недоступен.");
                    break;
                }
                case 2:
                    ReceiveP2PFileStart(remoteId, data.AsSpan(1));
                    break;
                case 3:
                    ReceiveP2PFileChunk(remoteId, data);
                    break;
                case 4:
                    FinishP2PFile(remoteId, data);
                    break;
                case 5:
                {
                    var error = JsonSerializer.Deserialize<P2PFileError>(data.AsSpan(1));
                    if (error != null)
                    {
                        _requestedP2PFiles.TryRemove(error.Id, out _);
                        if (_p2pDownloadButtons.TryRemove(error.Id, out var failedButton))
                            Dispatcher.BeginInvoke(new Action(() => { failedButton.IsEnabled = true; failedButton.Content = "Повторить"; }));
                        Dispatcher.BeginInvoke(new Action(() => StatusText.Text = "Ошибка прямой передачи: " + error.Message));
                    }
                    break;
                }
                case 6:
                {
                    var id = Encoding.UTF8.GetString(data, 1, data.Length - 1);
                    CancelIncomingP2PFile(id, remoteId);
                    break;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or FormatException or ArgumentException)
        {
            Dispatcher.BeginInvoke(new Action(() => StatusText.Text = "Ошибка P2P-передачи файла: " + ex.Message));
        }
    }

    private void ReceiveP2PFileStart(string remoteId, ReadOnlySpan<byte> payload)
    {
        var start = JsonSerializer.Deserialize<P2PFileStart>(payload);
        if (start == null || !Guid.TryParseExact(start.Id, "N", out _) ||
            string.IsNullOrWhiteSpace(start.Name) || start.Name.Length > 120 || start.Size < 0)
            throw new InvalidDataException("Некорректное описание файла.");

        if (!_requestedP2PFiles.TryGetValue(start.Id, out var requestedBy) || requestedBy != remoteId)
            throw new InvalidDataException("Получатель не запрашивал этот файл.");
        _requestedP2PFiles.TryRemove(start.Id, out _);
        if (_incomingP2PFiles.ContainsKey(start.Id))
            CancelIncomingP2PFile(start.Id, remoteId);

        AttachmentStore.EnsureSpace(start.Size, AttachmentStore.GetAvailableSpace());
        var path = AttachmentStore.NewPath(start.Name) + ".partial";
        var incoming = new IncomingP2PFile
        {
            Id = start.Id,
            SenderId = remoteId,
            Name = AttachmentStore.SafeName(start.Name),
            Size = start.Size,
            PartialPath = path,
            Stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None),
            Hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256)
        };
        if (!_incomingP2PFiles.TryAdd(start.Id, incoming))
        {
            incoming.Dispose();
            File.Delete(path);
            throw new IOException("Передача с таким ID уже существует.");
        }
        Dispatcher.BeginInvoke(new Action(() => StatusText.Text = $"Получение {incoming.Name}: 0% (напрямую от отправителя)"));
    }

    private void ReceiveP2PFileChunk(string remoteId, byte[] packet)
    {
        if (packet.Length <= 1 || packet.Length > AttachmentStore.ChunkSize + 33)
            throw new InvalidDataException("Некорректный блок файла.");
        if (packet.Length <= 33) throw new InvalidDataException("Пустой блок файла.");
        var id = Encoding.ASCII.GetString(packet, 1, 32);
        if (!_incomingP2PFiles.TryGetValue(id, out var incoming) || incoming.SenderId != remoteId)
            throw new InvalidDataException("Не найден ожидающий файл от этого отправителя.");
        var count = packet.Length - 33;
        if (count > AttachmentStore.ChunkSize || incoming.Received + count > incoming.Size)
            throw new InvalidDataException("Получено больше данных, чем заявлено.");
        incoming.Stream.Write(packet, 33, count);
        incoming.Hash.AppendData(packet, 33, count);
        incoming.Received += count;
        if (incoming.Received - incoming.LastUiReported >= 1024 * 1024 || incoming.Received == incoming.Size)
        {
            incoming.LastUiReported = incoming.Received;
            var percent = incoming.Size == 0 ? 100 : incoming.Received * 100d / incoming.Size;
            Dispatcher.BeginInvoke(new Action(() => StatusText.Text = $"Получение {incoming.Name}: {percent:0}%"));
        }
    }

    private void FinishP2PFile(string remoteId, byte[] packet)
    {
        if (packet.Length != 1 + 32 + 64) throw new InvalidDataException("Некорректная контрольная сумма.");
        var id = Encoding.ASCII.GetString(packet, 1, 32);
        var digest = Encoding.ASCII.GetString(packet, 33, 64);
        if (!_incomingP2PFiles.TryGetValue(id, out var existing) || existing.SenderId != remoteId ||
            !_incomingP2PFiles.TryRemove(id, out var incoming))
            throw new InvalidDataException("Не найдена активная передача от этого отправителя.");

        try
        {
            if (incoming.Received != incoming.Size)
                throw new InvalidDataException("Файл получен не полностью.");
            var actual = Convert.ToHexString(incoming.Hash.GetHashAndReset());
            if (!string.Equals(actual, digest, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Контрольная сумма файла не совпала.");

            incoming.Stream.Dispose();
            incoming.Hash.Dispose();
            var finalPath = incoming.PartialPath[..^8];
            File.Move(incoming.PartialPath, finalPath);
            Dispatcher.BeginInvoke(new Action(() =>
            {
                AddP2PDownloadedFileMessage(incoming.Name, finalPath, incoming.Size);
                if (_p2pDownloadButtons.TryRemove(id, out var completedButton))
                {
                    completedButton.Content = "Скачано";
                    completedButton.IsEnabled = false;
                }
                StatusText.Text = $"Файл {incoming.Name} получен напрямую. Render не передавал его содержимое.";
            }));
        }
        catch
        {
            incoming.Dispose();
            try { File.Delete(incoming.PartialPath); } catch { }
            throw;
        }
    }

    private void AddP2PDownloadedFileMessage(string name, string path, long size)
    {
        var stack = new StackPanel();
        stack.Children.Add(new TextBlock { Text = "Скачано напрямую", Foreground = Brushes.LightSteelBlue, FontSize = 11 });
        stack.Children.Add(new TextBlock { Text = $"{name} · {FormatFileSize(size)}", Foreground = Brushes.White, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) });
        var show = new Button { Content = "Показать в папке", HorizontalAlignment = HorizontalAlignment.Left, Padding = new Thickness(10, 5, 10, 5), Margin = new Thickness(0, 6, 0, 0) };
        show.Click += (_, _) => ShowDownloads(File.Exists(path) ? path : null);
        stack.Children.Add(show);
        ChatMessagesPanel.Children.Add(new Border { Child = stack, Background = new SolidColorBrush(Color.FromRgb(43, 47, 57)), CornerRadius = new CornerRadius(10), Padding = new Thickness(12), Margin = new Thickness(0, 0, 0, 8) });
        ChatScrollViewer.ScrollToEnd();
    }

    private async Task SendP2PFileAsync(string remoteId, string id, OutgoingP2PFile file)
    {
        try
        {
            if (_webrtc?.IsFileChannelOpen(remoteId) != true)
                throw new IOException("Прямое соединение с получателем потеряно.");
            var info = new FileInfo(file.Path);
            if (!info.Exists || info.Length != file.Size)
                throw new IOException("Исходный файл удалён или изменился после отправки сообщения.");

            var start = JsonSerializer.SerializeToUtf8Bytes(new P2PFileStart(id, file.Name, file.Size));
            await _webrtc.SendFileDataAsync(remoteId, MakeP2PFilePacket(2, start));
            using var source = new FileStream(file.Path, FileMode.Open, FileAccess.Read, FileShare.Read, AttachmentStore.ChunkSize, true);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[AttachmentStore.ChunkSize];
            long sent = 0;
            long lastUiReported = 0;
            int count;
            while ((count = await source.ReadAsync(buffer.AsMemory())) > 0)
            {
                hash.AppendData(buffer, 0, count);
                var chunk = new byte[count + 33];
                chunk[0] = 3;
                Encoding.ASCII.GetBytes(id).CopyTo(chunk, 1);
                Buffer.BlockCopy(buffer, 0, chunk, 33, count);
                await _webrtc.SendFileDataAsync(remoteId, chunk);
                sent += count;
                if (sent - lastUiReported >= 1024 * 1024 || sent == file.Size)
                {
                    lastUiReported = sent;
                    var percent = sent * 100d / Math.Max(1, file.Size);
                    Dispatcher.BeginInvoke(new Action(() => StatusText.Text = $"Отправка {file.Name} напрямую: {percent:0}%"));
                }
            }
            var digest = Encoding.ASCII.GetBytes(Convert.ToHexString(hash.GetHashAndReset()));
            var endPayload = new byte[32 + digest.Length];
            Encoding.ASCII.GetBytes(id).CopyTo(endPayload, 0);
            Buffer.BlockCopy(digest, 0, endPayload, 32, digest.Length);
            await _webrtc.SendFileDataAsync(remoteId, MakeP2PFilePacket(4, endPayload));
            Dispatcher.BeginInvoke(new Action(() => StatusText.Text = $"Файл {file.Name} передан напрямую получателю."));
        }
        catch (Exception ex)
        {
            await SendP2PFileErrorAsync(remoteId, id, ex.Message);
            Dispatcher.BeginInvoke(new Action(() => StatusText.Text = "Не удалось передать файл напрямую: " + ex.Message));
        }
    }

    private async Task SendP2PFileErrorAsync(string remoteId, string id, string message)
    {
        try
        {
            if (_webrtc?.IsFileChannelOpen(remoteId) != true) return;
            var payload = JsonSerializer.SerializeToUtf8Bytes(new P2PFileError(id, message));
            await _webrtc.SendFileDataAsync(remoteId, MakeP2PFilePacket(5, payload));
        }
        catch { }
    }

    private void CancelIncomingP2PFile(string id, string remoteId)
    {
        if (!_incomingP2PFiles.TryGetValue(id, out var existing) || existing.SenderId != remoteId ||
            !_incomingP2PFiles.TryRemove(id, out var incoming)) return;
        incoming.Dispose();
        try { File.Delete(incoming.PartialPath); } catch { }
    }
}
