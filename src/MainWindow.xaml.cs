using System.IO;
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
    private VoiceChatService? _voiceChat;
    private bool _microphoneEnabled;

    public MainWindow()
    {
        InitializeComponent();
        RelayTokenBox.Password = DeviceCredentialStore.Load() ?? string.Empty;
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
        var relayToken = RelayTokenBox.Password;
        if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(room) || string.IsNullOrWhiteSpace(relayToken))
        {
            StatusText.Text = "Укажи имя, комнату и ключ сервера.";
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
            socket.Options.SetRequestHeader("X-Kiri-Token", relayToken);
            _relaySocket = socket;
            StatusText.Text = $"РџРѕРґРєР»СЋС‡Р°СЋСЃСЊ Рє СЃРµСЂРІРµСЂСѓ {serverUri.Host}...";
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await socket.ConnectAsync(builder.Uri, timeout.Token);
            DeviceCredentialStore.Save(relayToken);
            _voiceChat = new VoiceChatService(socket);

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

                var payload = message.ToArray();
                if (result.MessageType == WebSocketMessageType.Binary)
                {
                    _voiceChat?.PlayReceivedAudio(payload);
                    continue;
                }
                var text = Encoding.UTF8.GetString(payload);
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

    private async void DisconnectButton_Click(object sender, RoutedEventArgs e)
    {
        try { _writer?.WriteLine("BYE"); } catch { }
        _client?.Close();
        _client = null;
        _writer = null;
        if (_voiceChat != null)
        {
            await _voiceChat.DisposeAsync();
            _voiceChat = null;
            _microphoneEnabled = false;
            MicrophoneButton.Content = "Микрофон: выкл.";
        }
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
        if (_relaySocket?.State != WebSocketState.Open || _voiceChat == null)
        {
            StatusText.Text = "Сначала подключись к интернет-комнате. Голосовой чат работает через WebSocket-сервер.";
            return;
        }

        try
        {
            if (!_microphoneEnabled)
            {
                _voiceChat.StartMicrophone();
                _microphoneEnabled = true;
                MicrophoneButton.Content = "Микрофон: вкл.";
                MicrophoneButton.Background = System.Windows.Media.Brushes.ForestGreen;
                StatusText.Text = "Микрофон включён. Для лучшего качества используй наушники.";
            }
            else
            {
                _voiceChat.StopMicrophone();
                _microphoneEnabled = false;
                MicrophoneButton.Content = "Микрофон: выкл.";
                MicrophoneButton.Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(69, 74, 86));
                StatusText.Text = "Микрофон выключен.";
            }
        }
        catch (Exception ex)
        {
            _microphoneEnabled = false;
            StatusText.Text = $"Не удалось включить микрофон: {ex.Message}";
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        DisconnectButton_Click(this, new RoutedEventArgs());
        base.OnClosed(e);
    }
}