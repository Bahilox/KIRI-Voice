[Reading 522 lines from start (total: 522 lines, 0 remaining)]

﻿using System.IO;
using System.Diagnostics;
using System.IO.Compression;
using System.Net.Http;
using System.Text.Json;
using System.Security.Cryptography;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Windows;

namespace KiriVoice;

public partial class MainWindow : Window
{
    private const int Port = 5050;
    private TcpListener? _listener;
    private TcpClient? _client;
    private StreamWriter? _writer;
    private CancellationTokenSource? _serverCts;
    private ClientWebSocket? _relaySocket;
    private bool _microphoneEnabled;

    public MainWindow()
    {
        InitializeComponent();
        Loaded += async (_, _) => await CheckForUpdatesAsync();
    }


    private async Task CheckForUpdatesAsync()
    {
        try
        {
            using var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("KIRI-Voice-Updater");
            var json = await http.GetStringAsync("https://api.github.com/repos/Bahilox/KIRI-Voice/releases/latest");
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var remoteVersionText = (root.GetProperty("tag_name").GetString() ?? "").TrimStart('v', 'V');
            if (!Version.TryParse(remoteVersionText, out var remoteVersion)) return;

            var currentVersion = typeof(MainWindow).Assembly.GetName().Version ?? new Version(0, 0);
            if (remoteVersion <= currentVersion) return;

            var asset = root.GetProperty("assets").EnumerateArray()
                .FirstOrDefault(a => a.GetProperty("name").GetString() == "KIRI-Voice-win-x64.zip");
            if (asset.ValueKind == JsonValueKind.Undefined) return;

            var downloadUrl = asset.GetProperty("browser_download_url").GetString();
            var digest = asset.TryGetProperty("digest", out var digestElement) ? digestElement.GetString() : null;
            if (string.IsNullOrWhiteSpace(downloadUrl) || string.IsNullOrWhiteSpace(digest) ||
                !digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
                return;

            var answer = MessageBox.Show(
                $"Доступно обновление KIRI Voice {remoteVersionText}.\nУстановленная версия: {currentVersion}.\n\nОбновить сейчас?",
                "Обновление KIRI Voice", MessageBoxButton.YesNo, MessageBoxImage.Information);
            if (answer != MessageBoxResult.Yes) return;

            var progress = new UpdateProgressWindow(remoteVersionText);
            progress.Show();
            progress.SetStage(0, "Проверка новой версии", "Релиз найден, подготовка загрузки...", 100, "Готово");

            var tempRoot = Path.Combine(Path.GetTempPath(), "KIRI-Voice-Update");
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true);
            Directory.CreateDirectory(tempRoot);

            var zipPath = Path.Combine(tempRoot, "update.zip");
            var downloadTimer = Stopwatch.StartNew();
            progress.SetStage(1, "Скачивание обновления", "Подключение к GitHub...", 0, "Расчёт оставшегося времени...");
            using (var response = await http.GetAsync(downloadUrl, HttpCompletionOption.ResponseHeadersRead))
            {
                response.EnsureSuccessStatusCode();
                var totalBytes = response.Content.Headers.ContentLength;
                await using var input = await response.Content.ReadAsStreamAsync();
                await using var output = new FileStream(zipPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true);
                var buffer = new byte[81920];
                long received = 0;
                int read;
                while ((read = await input.ReadAsync(buffer)) > 0)
                {
                    await output.WriteAsync(buffer.AsMemory(0, read));
                    received += read;
                    var percent = totalBytes is > 0 ? received * 100d / totalBytes.Value : 0;
                    var speed = received / Math.Max(downloadTimer.Elapsed.TotalSeconds, 0.5);
                    var etaSeconds = totalBytes is > 0 && speed > 0
                        ? TimeSpan.FromSeconds(Math.Max(0, (totalBytes.Value - received) / speed))
                        : TimeSpan.Zero;
                    var sizeText = totalBytes is > 0
                        ? $"{received / 1024d / 1024d:0.0} из {totalBytes.Value / 1024d / 1024d:0.0} МБ"
                        : $"{received / 1024d / 1024d:0.0} МБ";
                    var etaText = totalBytes is > 0 && received > 0
                        ? $"Осталось примерно {FormatDuration(etaSeconds)}"
                        : "Рассчитываем время...";
                    progress.SetStage(1, "Скачивание обновления", sizeText, totalBytes is > 0 ? percent : null, etaText);
                }
            }

            await using var hashStream = File.OpenRead(zipPath);
            var actualHash = Convert.ToHexString(await SHA256.HashDataAsync(hashStream)).ToLowerInvariant();
            if (!CryptographicOperations.FixedTimeEquals(
                Encoding.ASCII.GetBytes(actualHash),
                Encoding.ASCII.GetBytes(digest["sha256:".Length..].ToLowerInvariant())))
                throw new InvalidDataException("Контрольная сумма обновления не совпала. Установка отменена.");

            var extractPath = Path.Combine(tempRoot, "files");
            Directory.CreateDirectory(extractPath);
            progress.SetStage(2, "Распаковка архива", "Подготовка файлов...", 0, "Обычно несколько секунд");
            using (var archive = ZipFile.OpenRead(zipPath))
            {
                var entries = archive.Entries.Where(e => !string.IsNullOrEmpty(e.Name)).ToArray();
                var totalUncompressed = Math.Max(1L, entries.Sum(e => e.Length));
                long extracted = 0;
                var timer = Stopwatch.StartNew();
                foreach (var entry in entries)
                {
                    var destination = Path.GetFullPath(Path.Combine(extractPath, entry.FullName));
                    if (!destination.StartsWith(Path.GetFullPath(extractPath) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("Архив содержит недопустимый путь.");
                    Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                    await using var source = entry.Open();
                    await using var target = new FileStream(destination, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true);
                    var buffer = new byte[81920];
                    int read;
                    while ((read = await source.ReadAsync(buffer)) > 0)
                    {
                        await target.WriteAsync(buffer.AsMemory(0, read));
                        extracted += read;
                        var percent = extracted * 100d / totalUncompressed;
                        var speed = extracted / Math.Max(timer.Elapsed.TotalSeconds, 0.5);
                        var remaining = TimeSpan.FromSeconds(Math.Max(0, (totalUncompressed - extracted) / Math.Max(speed, 1)));
                        progress.SetStage(2, "Распаковка архива",
                            $"{Path.GetFileName(entry.FullName)}",
                            percent, $"Осталось примерно {FormatDuration(remaining)}");
                    }
                }
            }

            progress.SetStage(3, "Замена файлов программы", "Подготовка установщика...", null, "Около 5–15 секунд");
            var appDirectory = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar);
            var updaterPath = Path.Combine(tempRoot, "install-update.cmd");
            var exePath = Environment.ProcessPath ?? Path.Combine(appDirectory, "KiriVoice.exe");
            var script = $"""
@echo off
setlocal
:waitloop
tasklist /FI "PID eq {Environment.ProcessId}" 2>NUL | find "{Environment.ProcessId}" >NUL
if not errorlevel 1 (
  timeout /t 1 /nobreak >NUL
  goto waitloop
)
robocopy "{extractPath}" "{appDirectory}" /E /R:3 /W:1
if errorlevel 8 exit /b 1
start "" "{exePath}"
rmdir /S /Q "{tempRoot}"
""";
            await File.WriteAllTextAsync(updaterPath, script, Encoding.Default);
            progress.SetStage(4, "Перезапуск KIRI Voice", "Файлы готовы. Приложение перезапустится автоматически...", null, "Несколько секунд");
            await Task.Delay(900);
            Process.Start(new ProcessStartInfo
            {
                FileName = updaterPath,
                UseShellExecute = true,
                WindowStyle = ProcessWindowStyle.Hidden
            });
            Application.Current.Shutdown();
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                $"Не удалось проверить или установить обновление.\n{ex.Message}",
                "Обновление KIRI Voice",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
    }

    private static string FormatDuration(TimeSpan time)
    {
        if (time.TotalSeconds < 60) return $"{Math.Max(1, (int)Math.Ceiling(time.TotalSeconds))} сек.";
        return $"{(int)time.TotalMinutes} мин. {time.Seconds} сек.";
    }
    private async void ListenButton_Click(object sender, RoutedEventArgs e)
    {
        if (_listener != null)
        {
            StatusText.Text = "РћР¶РёРґР°РЅРёРµ РїРѕРґРєР»СЋС‡РµРЅРёР№ СѓР¶Рµ Р·Р°РїСѓС‰РµРЅРѕ.";
            return;
        }

        try
        {
            _serverCts = new CancellationTokenSource();
            _listener = new TcpListener(IPAddress.Any, Port);
            _listener.Start();
            NetworkStatusText.Text = "в—Џ  РћР¶РёРґР°РµС‚ РїРѕРґРєР»СЋС‡РµРЅРёСЏ";
            NetworkStatusText.Foreground = System.Windows.Media.Brushes.LightGreen;
            CallStatusText.Text = $"РћР¶РёРґР°РЅРёРµ РЅР° РїРѕСЂС‚Сѓ {Port}";
            StatusText.Text = $"РЎРµСЂРІРµСЂ Р·Р°РїСѓС‰РµРЅ. РћР¶РёРґР°СЋ РїРѕРґРєР»СЋС‡РµРЅРёРµ РЅР° РїРѕСЂС‚Сѓ {Port}...";

            while (!_serverCts.IsCancellationRequested)
            {
                var incoming = await _listener.AcceptTcpClientAsync(_serverCts.Token);
                if (_client != null)
                {
                    using var rejectWriter = new StreamWriter(incoming.GetStream(), Encoding.UTF8) { AutoFlush = true };
                    await rejectWriter.WriteLineAsync("BUSY");
                    incoming.Close();
                    continue;
                }

                _client = incoming;
                _ = HandleClientAsync(incoming);
            }
        }
        catch (OperationCanceledException) { }
        catch (SocketException ex)
        {
            StatusText.Text = $"РћС€РёР±РєР° СЃРµСЂРІРµСЂР°: {ex.Message}";
            StopServer();
        }
        catch (Exception ex)
        {
            StatusText.Text = $"РћС€РёР±РєР°: {ex.Message}";
            StopServer();
        }
    }

    private async Task HandleClientAsync(TcpClient client)
    {
        try
        {
            using var reader = new StreamReader(client.GetStream(), Encoding.UTF8, leaveOpen: true);
            _writer = new StreamWriter(client.GetStream(), new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
            var hello = await reader.ReadLineAsync();
            if (hello == null || !hello.StartsWith("HELLO|"))
                throw new IOException("РќРµ РїРѕР»СѓС‡РµРЅРѕ РёРјСЏ РїРѕР»СЊР·РѕРІР°С‚РµР»СЏ.");

            var peerName = hello[6..];
            Dispatcher.Invoke(() =>
            {
                PeerNameText.Text = peerName;
                PeerDetailsText.Text = $"РџРѕРґРєР»СЋС‡С‘РЅ: {client.Client.RemoteEndPoint}";
                CallStatusText.Text = "РЎРѕРµРґРёРЅРµРЅРёРµ СѓСЃС‚Р°РЅРѕРІР»РµРЅРѕ";
                StatusText.Text = $"РџРѕР»СЊР·РѕРІР°С‚РµР»СЊ {peerName} РїРѕРґРєР»СЋС‡РёР»СЃСЏ!";
                NetworkStatusText.Text = "в—Џ  РџРѕР»СЊР·РѕРІР°С‚РµР»СЊ РїРѕРґРєР»СЋС‡С‘РЅ";
            });

            await _writer.WriteLineAsync("WELCOME");
            while (await reader.ReadLineAsync() is not null) { }
        }
        catch (Exception ex)
        {
            Dispatcher.Invoke(() => StatusText.Text = $"РЎРѕРµРґРёРЅРµРЅРёРµ Р·Р°РІРµСЂС€РµРЅРѕ: {ex.Message}");
        }
        finally
        {
            if (ReferenceEquals(_client, client))
            {
                _client = null;
                _writer = null;
                Dispatcher.Invoke(() =>
                {
                    PeerNameText.Text = "РџРѕРєР° РЅРёРєС‚Рѕ РЅРµ РїРѕРґРєР»СЋС‡С‘РЅ";
                    PeerDetailsText.Text = "Р—РґРµСЃСЊ РїРѕСЏРІРёС‚СЃСЏ РёРЅС„РѕСЂРјР°С†РёСЏ Рѕ РїРѕРґРєР»СЋС‡РµРЅРёРё.";
                    CallStatusText.Text = "РћР¶РёРґР°РЅРёРµ СЃРѕРµРґРёРЅРµРЅРёСЏ";
                    NetworkStatusText.Text = _listener == null ? "в—Џ  РќРµ РїРѕРґРєР»СЋС‡С‘РЅ" : "в—Џ  РћР¶РёРґР°РµС‚ РїРѕРґРєР»СЋС‡РµРЅРёСЏ";
                });
            }
            client.Close();
        }
    }

    private async void ConnectButton_Click(object sender, RoutedEventArgs e)
    {
        if (_client != null || _relaySocket != null)
        {
            StatusText.Text = "РЎРЅР°С‡Р°Р»Р° РѕС‚РєР»СЋС‡РёСЃСЊ РѕС‚ С‚РµРєСѓС‰РµРіРѕ СЃРѕРµРґРёРЅРµРЅРёСЏ.";
            return;
        }

        var ip = IpAddressBox.Text.Trim();
        var name = UserNameBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            StatusText.Text = "РЈРєР°Р¶Рё СЃРІРѕС‘ РёРјСЏ.";
            return;
        }

        try
        {
            StatusText.Text = $"РџРѕРґРєР»СЋС‡Р°СЋСЃСЊ Рє {ip}:{Port}...";
            var client = new TcpClient();
            await client.ConnectAsync(ip, Port);
            _client = client;
            var stream = client.GetStream();
            _writer = new StreamWriter(stream, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
            var reader = new StreamReader(stream, Encoding.UTF8, leaveOpen: true);
            await _writer.WriteLineAsync($"HELLO|{name}");
            var response = await reader.ReadLineAsync();

            if (response != "WELCOME")
            {
                client.Close();
                _client = null;
                StatusText.Text = response == "BUSY" ? "РЎРµСЂРІРµСЂ СѓР¶Рµ Р·Р°РЅСЏС‚ РґСЂСѓРіРёРј РїРѕРґРєР»СЋС‡РµРЅРёРµРј." : "РЎРµСЂРІРµСЂ РЅРµ РїРѕРґС‚РІРµСЂРґРёР» РїРѕРґРєР»СЋС‡РµРЅРёРµ.";
                return;
            }

            NetworkStatusText.Text = "в—Џ  РџРѕРґРєР»СЋС‡РµРЅРѕ";
            NetworkStatusText.Foreground = System.Windows.Media.Brushes.LightGreen;
            PeerNameText.Text = "РЎРѕРµРґРёРЅРµРЅРёРµ СѓСЃС‚Р°РЅРѕРІР»РµРЅРѕ";
            PeerDetailsText.Text = $"РџРѕРґРєР»СЋС‡РµРЅРѕ Рє {ip}:{Port}";
            CallStatusText.Text = "TCP-СЃРѕРµРґРёРЅРµРЅРёРµ Р°РєС‚РёРІРЅРѕ";
            StatusText.Text = $"РЈСЃРїРµС€РЅРѕ РїРѕРґРєР»СЋС‡РёР»РёСЃСЊ Рє {ip}.";

            _ = MonitorClientAsync(client, reader);
        }
        catch (Exception ex)
        {
            _client?.Close();
            _client = null;
            StatusText.Text = $"РќРµ СѓРґР°Р»РѕСЃСЊ РїРѕРґРєР»СЋС‡РёС‚СЊСЃСЏ: {ex.Message}";
        }
    }

    private async Task MonitorClientAsync(TcpClient client, StreamReader reader)
    {
        try { while (await reader.ReadLineAsync() is not null) { } }
        catch { }
        finally
        {
            if (ReferenceEquals(_client, client))
            {
                _client = null;
                _writer = null;
                Dispatcher.Invoke(() =>
                {
                    NetworkStatusText.Text = "в—Џ  РќРµ РїРѕРґРєР»СЋС‡С‘РЅ";
                    PeerNameText.Text = "РџРѕРєР° РЅРёРєС‚Рѕ РЅРµ РїРѕРґРєР»СЋС‡С‘РЅ";
                    PeerDetailsText.Text = "РЎРѕРµРґРёРЅРµРЅРёРµ Р·Р°РєСЂС‹С‚Рѕ.";
                    CallStatusText.Text = "РћР¶РёРґР°РЅРёРµ СЃРѕРµРґРёРЅРµРЅРёСЏ";
                    StatusText.Text = "РЎРѕР±РµСЃРµРґРЅРёРє РѕС‚РєР»СЋС‡РёР»СЃСЏ.";
                });
            }
            client.Close();
        }
    }

    private async void ConnectInternetButton_Click(object sender, RoutedEventArgs e)
    {
        if (_client != null || _listener != null || _relaySocket != null)
        {
            StatusText.Text = "РЎРЅР°С‡Р°Р»Р° Р·Р°РІРµСЂС€Рё С‚РµРєСѓС‰РµРµ Р»РѕРєР°Р»СЊРЅРѕРµ РёР»Рё РёРЅС‚РµСЂРЅРµС‚-СЃРѕРµРґРёРЅРµРЅРёРµ.";
            return;
        }

        var name = UserNameBox.Text.Trim();
        var room = RoomIdBox.Text.Trim();
        var address = RelayAddressBox.Text.Trim().TrimEnd('/');
        if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(room))
        {
            StatusText.Text = "РЈРєР°Р¶Рё РёРјСЏ РїРѕР»СЊР·РѕРІР°С‚РµР»СЏ Рё РЅР°Р·РІР°РЅРёРµ РєРѕРјРЅР°С‚С‹.";
            return;
        }

        if (!Uri.TryCreate(address, UriKind.Absolute, out var serverUri) ||
            (serverUri.Scheme != "ws" && serverUri.Scheme != "wss"))
        {
            StatusText.Text = "РђРґСЂРµСЃ СЃРµСЂРІРµСЂР° РґРѕР»Р¶РµРЅ РЅР°С‡РёРЅР°С‚СЊСЃСЏ СЃ ws:// РёР»Рё wss://.";
            return;
        }

        if (room.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-' && c != '_') ||
            name.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-' && c != '_'))
        {
            StatusText.Text = "Р”Р»СЏ С‚РµСЃС‚Р° РёРјСЏ Рё РєРѕРјРЅР°С‚Р° РґРѕР»Р¶РЅС‹ СЃРѕРґРµСЂР¶Р°С‚СЊ С‚РѕР»СЊРєРѕ Р»Р°С‚РёРЅСЃРєРёРµ Р±СѓРєРІС‹, С†РёС„СЂС‹, РґРµС„РёСЃ РёР»Рё _.";
            return;
        }

        try
        {
            var builder = new UriBuilder(serverUri)
            {
                Path = $"/ws/{Uri.EscapeDataString(room)}/{Uri.EscapeDataString(name)}"
            };
            var socket = new ClientWebSocket();
            _relaySocket = socket;
            StatusText.Text = $"РџРѕРґРєР»СЋС‡Р°СЋСЃСЊ Рє СЃРµСЂРІРµСЂСѓ {serverUri.Host}...";
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await socket.ConnectAsync(builder.Uri, timeout.Token);

            NetworkStatusText.Text = "в—Џ  РџРѕРґРєР»СЋС‡РµРЅРѕ Рє РёРЅС‚РµСЂРЅРµС‚-СЃРµСЂРІРµСЂСѓ";
            NetworkStatusText.Foreground = System.Windows.Media.Brushes.LightGreen;
            PeerNameText.Text = $"РљРѕРјРЅР°С‚Р°: {room}";
            PeerDetailsText.Text = $"РЎРµСЂРІРµСЂ: {serverUri.Host}";
            CallStatusText.Text = "WebSocket-СЃРѕРµРґРёРЅРµРЅРёРµ СѓСЃС‚Р°РЅРѕРІР»РµРЅРѕ";
            StatusText.Text = "РџРѕРґРєР»СЋС‡РµРЅРѕ. РћР¶РёРґР°РµРј РІС‚РѕСЂРѕРіРѕ СѓС‡Р°СЃС‚РЅРёРєР° РєРѕРјРЅР°С‚С‹.";

            _ = ReceiveRelayMessagesAsync(socket);
        }
        catch (Exception ex)
        {
            _relaySocket?.Dispose();
            _relaySocket = null;
            NetworkStatusText.Text = "в—Џ  РќРµ РїРѕРґРєР»СЋС‡С‘РЅ";
            StatusText.Text = $"РќРµ СѓРґР°Р»РѕСЃСЊ РїРѕРґРєР»СЋС‡РёС‚СЊСЃСЏ Рє СЃРµСЂРІРµСЂСѓ: {ex.Message}";
        }
    }

    private async Task ReceiveRelayMessagesAsync(ClientWebSocket socket)
    {
        var buffer = new byte[16 * 1024];
        try
        {
            while (socket.State == WebSocketState.Open)
            {
                using var message = new MemoryStream();
                WebSocketReceiveResult result;
                do
                {
                    result = await socket.ReceiveAsync(buffer, CancellationToken.None);
                    if (result.MessageType == WebSocketMessageType.Close)
                        return;
                    message.Write(buffer, 0, result.Count);
                }
                while (!result.EndOfMessage);

                var text = Encoding.UTF8.GetString(message.ToArray());
                Dispatcher.Invoke(() =>
                {
                    if (text.StartsWith("JOIN|"))
                    {
                        var peer = text[5..];
                        PeerNameText.Text = peer;
                        PeerDetailsText.Text = "РЈС‡Р°СЃС‚РЅРёРє РїРѕРґРєР»СЋС‡РёР»СЃСЏ Рє РѕР±С‰РµР№ РєРѕРјРЅР°С‚Рµ.";
                        StatusText.Text = $"Р’ РєРѕРјРЅР°С‚Рµ РїРѕСЏРІРёР»СЃСЏ СѓС‡Р°СЃС‚РЅРёРє: {peer}";
                    }
                    else if (text.StartsWith("LEAVE|"))
                    {
                        PeerNameText.Text = $"РљРѕРјРЅР°С‚Р°: {RoomIdBox.Text.Trim()}";
                        PeerDetailsText.Text = "Р”СЂСѓРіРѕР№ СѓС‡Р°СЃС‚РЅРёРє РѕС‚РєР»СЋС‡РёР»СЃСЏ.";
                        StatusText.Text = "РЈС‡Р°СЃС‚РЅРёРє РїРѕРєРёРЅСѓР» РєРѕРјРЅР°С‚Сѓ.";
                    }
                    else
                    {
                        PeerDetailsText.Text = "РџРѕР»СѓС‡РµРЅРѕ СЃРѕРѕР±С‰РµРЅРёРµ РѕС‚ СѓС‡Р°СЃС‚РЅРёРєР°.";
                        StatusText.Text = $"РџРѕР»СѓС‡РµРЅРѕ СЃРѕРѕР±С‰РµРЅРёРµ ({message.Length} Р±Р°Р№С‚).";
                    }
                });
            }
        }
        catch (Exception ex)
        {
            Dispatcher.Invoke(() => StatusText.Text = $"РЎРІСЏР·СЊ СЃ СЃРµСЂРІРµСЂРѕРј РїСЂРµСЂРІР°РЅР°: {ex.Message}");
        }
        finally
        {
            if (ReferenceEquals(_relaySocket, socket))
            {
                _relaySocket = null;
                Dispatcher.Invoke(() =>
                {
                    NetworkStatusText.Text = "в—Џ  РќРµ РїРѕРґРєР»СЋС‡С‘РЅ";
                    NetworkStatusText.Foreground = System.Windows.Media.Brushes.Orange;
                    CallStatusText.Text = "РЎРѕРµРґРёРЅРµРЅРёРµ СЃ СЃРµСЂРІРµСЂРѕРј Р·Р°РєСЂС‹С‚Рѕ";
                });
            }
            socket.Dispose();
        }
    }

    private void DisconnectButton_Click(object sender, RoutedEventArgs e)
    {
        try { _writer?.WriteLine("BYE"); } catch { }
        _client?.Close();
        _client = null;
        _writer = null;
        if (_relaySocket != null)
        {
            try { _relaySocket.Abort(); } catch { }
            _relaySocket.Dispose();
            _relaySocket = null;
        }
        StopServer();
        NetworkStatusText.Text = "в—Џ  РќРµ РїРѕРґРєР»СЋС‡С‘РЅ";
        NetworkStatusText.Foreground = System.Windows.Media.Brushes.Orange;
        PeerNameText.Text = "РџРѕРєР° РЅРёРєС‚Рѕ РЅРµ РїРѕРґРєР»СЋС‡С‘РЅ";
        PeerDetailsText.Text = "РЎРѕРµРґРёРЅРµРЅРёРµ Р·Р°РєСЂС‹С‚Рѕ.";
        CallStatusText.Text = "РћР¶РёРґР°РЅРёРµ СЃРѕРµРґРёРЅРµРЅРёСЏ";
        StatusText.Text = "РЎРѕРµРґРёРЅРµРЅРёРµ РѕСЃС‚Р°РЅРѕРІР»РµРЅРѕ.";
    }

    private void StopServer()
    {
        _serverCts?.Cancel();
        _listener?.Stop();
        _listener = null;
        _serverCts?.Dispose();
        _serverCts = null;
    }

    private void MicrophoneButton_Click(object sender, RoutedEventArgs e)
    {
        _microphoneEnabled = !_microphoneEnabled;
        StatusText.Text = _microphoneEnabled ? "РњРёРєСЂРѕС„РѕРЅ РїРѕРґРєР»СЋС‡РёРј РЅР° СЃР»РµРґСѓСЋС‰РµРј СЌС‚Р°РїРµ." : "РњРёРєСЂРѕС„РѕРЅ РІС‹РєР»СЋС‡РµРЅ.";
    }

    protected override void OnClosed(EventArgs e)
    {
        DisconnectButton_Click(this, new RoutedEventArgs());
        base.OnClosed(e);
    }
}







--- C:\Gipit\KIRI Voice\UpdateProgressWindow.cs contents: ---using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace KiriVoice;

public sealed class UpdateProgressWindow : Window
{
    private readonly TextBlock _stage;
    private readonly TextBlock _percent;
    private readonly TextBlock _details;
    private readonly TextBlock _eta;
    private readonly ProgressBar _bar;
    private readonly StackPanel _steps;
    private readonly string[] _stepNames =
    {
        "Проверка новой версии",
        "Скачивание файлов",
        "Распаковка архива",
        "Замена файлов программы",
        "Перезапуск KIRI Voice"
    };
    private readonly TextBlock[] _stepLabels = new TextBlock[5];
    private int _currentStep = -1;

    public UpdateProgressWindow(string version)
    {
        Title = "Обновление KIRI Voice";
        Width = 480;
        Height = 470;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Background = new SolidColorBrush(Color.FromRgb(23, 25, 31));
        Foreground = Brushes.White;
        FontFamily = new FontFamily("Segoe UI");
        ShowInTaskbar = true;

        var root = new StackPanel { Margin = new Thickness(26) };
        root.Children.Add(new TextBlock
        {
            Text = "Обновление KIRI Voice",
            FontSize = 14,
            Foreground = new SolidColorBrush(Color.FromRgb(161, 166, 179))
        });
        root.Children.Add(new TextBlock
        {
            Text = $"Установка версии {version}",
            FontSize = 25,
            FontWeight = FontWeights.Bold,
            Margin = new Thickness(0, 5, 0, 22)
        });

        _stage = new TextBlock { Text = "Подготовка...", FontSize = 15, FontWeight = FontWeights.SemiBold };
        root.Children.Add(_stage);

        var line = new Grid { Margin = new Thickness(0, 14, 0, 7) };
        _bar = new ProgressBar
        {
            Height = 12,
            Minimum = 0,
            Maximum = 100,
            Value = 0,
            Foreground = new SolidColorBrush(Color.FromRgb(88, 101, 242)),
            Background = new SolidColorBrush(Color.FromRgb(53, 57, 68))
        };
        line.Children.Add(_bar);
        root.Children.Add(line);

        var info = new Grid();
        info.ColumnDefinitions.Add(new ColumnDefinition());
        info.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _details = new TextBlock { Text = "Ожидание", Foreground = new SolidColorBrush(Color.FromRgb(161, 166, 179)), FontSize = 12 };
        _percent = new TextBlock { Text = "0%", FontWeight = FontWeights.SemiBold, FontSize = 12 };
        Grid.SetColumn(_percent, 1);
        info.Children.Add(_details);
        info.Children.Add(_percent);
        root.Children.Add(info);

        _eta = new TextBlock
        {
            Text = "Оценка времени появится после начала операции",
            Foreground = new SolidColorBrush(Color.FromRgb(161, 166, 179)),
            FontSize = 12,
            Margin = new Thickness(0, 5, 0, 20)
        };
        root.Children.Add(_eta);

        root.Children.Add(new Border
        {
            Height = 1,
            Background = new SolidColorBrush(Color.FromRgb(53, 57, 68)),
            Margin = new Thickness(0, 0, 0, 16)
        });

        _steps = new StackPanel();
        for (var i = 0; i < _stepNames.Length; i++)
        {
            var label = new TextBlock
            {
                Text = "○  " + _stepNames[i],
                FontSize = 13,
                Foreground = new SolidColorBrush(Color.FromRgb(130, 136, 150)),
                Margin = new Thickness(0, 6, 0, 6)
            };
            _stepLabels[i] = label;
            _steps.Children.Add(label);
        }
        root.Children.Add(_steps);
        Content = root;
    }

    public void SetStage(int step, string title, string details, double? progress = null, string eta = "")
    {
        Dispatcher.Invoke(() =>
        {
            if (step >= 0 && step < _stepLabels.Length)
            {
                _currentStep = step;
                for (var i = 0; i < _stepLabels.Length; i++)
                {
                    var prefix = i < step ? "✓  " : i == step ? "●  " : "○  ";
                    _stepLabels[i].Text = prefix + _stepNames[i];
                    _stepLabels[i].Foreground = i < step
                        ? Brushes.LightGreen
                        : i == step ? Brushes.White : new SolidColorBrush(Color.FromRgb(130, 136, 150));
                }
            }

            _stage.Text = title;
            _details.Text = details;
            _eta.Text = eta;
            if (progress.HasValue)
            {
                _bar.IsIndeterminate = false;
                _bar.Value = Math.Clamp(progress.Value, 0, 100);
                _percent.Text = $"{_bar.Value:0}%";
            }
            else
            {
                _bar.IsIndeterminate = true;
                _percent.Text = "…";
            }
        });
    }
}