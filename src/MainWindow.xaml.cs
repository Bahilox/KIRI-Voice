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
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using NAudio.Wave;
using System.Windows.Threading;

namespace KiriVoice;

public partial class MainWindow : Window
{
    private const int Port = 5050;
    private TcpListener? _listener;
    private TcpClient? _client;
    private StreamWriter? _writer;
    private CancellationTokenSource? _serverCts;
    private ClientWebSocket? _relaySocket;
    private ClientWebSocket? _presenceSocket;
    private readonly SemaphoreSlim _presenceSendLock = new(1, 1);
    private string _friendCode = "";
    private string? _availableUpdateVersion;
    private string? _availableUpdateUrl;
    private string? _availableUpdateDigest;
    private readonly List<FriendContact> _friends = new();
    private readonly Dictionary<string, string> _participantNames = new(StringComparer.OrdinalIgnoreCase);
    private VoiceChatService? _voiceChat;
    private LocalLanVoiceService? _localVoiceChat;
    private WebRtcPeerService? _webrtc;
    private readonly SemaphoreSlim _relaySendLock = new(1, 1);
    private bool _microphoneEnabled;
    private bool _isDeafened;
    private int _selectedInputDeviceIndex = -1;
    private int _selectedOutputDeviceIndex = -1;
    private bool _loadingAudioDevices;
    private DispatcherTimer? _screenShareTimer;
    private ScreenShareSource? _screenShareSource;
    private bool _systemAudioShareEnabled;
    private DispatcherTimer? _hostPingTimer;
    private string _currentRoomHostId = "";
    private string _roomHostMode = "auto";
    private long _lastHostPingTicks;
    private Window? _screenViewerWindow;
    private Image? _screenViewerImage;
    private readonly HashSet<string> _roomParticipants = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _speakingParticipants = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Border> _participantAvatarBorders = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, byte[]> _participantAvatarBytes = new(StringComparer.OrdinalIgnoreCase);
    private byte[]? _myAvatarBytes;
    private string _profileName = "Пользователь";
    private static string ProfileFilePath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "KIRI Voice", "profile.txt");
    private static string FriendCodeFilePath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "KIRI Voice", "friend-code.txt");
    private static string FriendsFilePath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "KIRI Voice", "friends.json");
    private static string InputDeviceFilePath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "KIRI Voice", "microphone-device.txt");
    private static string OutputDeviceFilePath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "KIRI Voice", "speaker-device.txt");
    private static string AvatarFilePath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "KIRI Voice", "avatar.jpg");

    public MainWindow()
    {
        InitializeComponent();
        DataObject.AddPastingHandler(ChatInputBox, ChatFiles_Paste);
        _profileName = LoadProfileName();
        _friendCode = LoadOrCreateFriendCode();
        _selectedInputDeviceIndex = LoadInputDeviceIndex();
        _selectedOutputDeviceIndex = LoadOutputDeviceIndex();
        InitializeAudioPopup();
        _myAvatarBytes = LoadAvatarBytes();
        _friends.AddRange(LoadFriends());
        ProfileNameText.Text = _profileName;
        UserNameBox.Text = _profileName;
        if (_myAvatarBytes != null) ProfileAvatarImage.Source = CreateAvatarImage(_myAvatarBytes);
        _participantAvatarBytes[_friendCode] = _myAvatarBytes ?? Array.Empty<byte>();
        ProfileNameText.ToolTip = $"ID друга: {_friendCode}";
        UpdateMicrophoneAppearance();
        SetVoiceUiVisibility(false);
        RefreshFriends();
        Loaded += async (_, _) =>
        {
            await CheckForUpdatesAsync();
            await ConnectPresenceAsync();
        };
    }


    private async Task CheckForUpdatesAsync()
    {
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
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

            _availableUpdateVersion = remoteVersionText;
            _availableUpdateUrl = downloadUrl;
            _availableUpdateDigest = digest;
            UpdateBannerTitle.Text = $"Доступно обновление KIRI Voice {_availableUpdateVersion}";
            UpdateBannerDetails.Text = $"Установлена версия {currentVersion}. Обновление можно установить сейчас или позже.";
            UpdateBanner.Visibility = Visibility.Visible;
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Не удалось проверить обновления: {ex.Message}";
        }
    }

    private async void InstallUpdateButton_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_availableUpdateVersion) ||
            string.IsNullOrWhiteSpace(_availableUpdateUrl) ||
            string.IsNullOrWhiteSpace(_availableUpdateDigest)) return;

        UpdateBanner.Visibility = Visibility.Collapsed;
        await InstallUpdateAsync();
    }

    private void DismissUpdateButton_Click(object sender, RoutedEventArgs e)
    {
        UpdateBanner.Visibility = Visibility.Collapsed;
    }

    private async Task InstallUpdateAsync()
    {
        var remoteVersionText = _availableUpdateVersion!;
        var downloadUrl = _availableUpdateUrl!;
        var digest = _availableUpdateDigest!;
        try
        {
            using var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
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
            StatusText.Text = $"Не удалось установить обновление: {ex.Message}";
        }
    }

    private static string FormatDuration(TimeSpan time)
    {
        if (time.TotalSeconds < 60) return $"{Math.Max(1, (int)Math.Ceiling(time.TotalSeconds))} сек.";
        return $"{(int)time.TotalMinutes} мин. {time.Seconds} сек.";
    }
    private async void ListenButton_Click(object sender, RoutedEventArgs e)
    {
        if (_localVoiceChat != null || _relaySocket != null)
        {
            StatusText.Text = "Сначала заверши текущее соединение.";
            return;
        }
        try
        {
            _localVoiceChat = await LocalLanVoiceService.StartHostAsync(Port, _selectedInputDeviceIndex);
            _localVoiceChat.PeerCountChanged += LocalVoicePeerCountChanged;
            SetVoiceUiVisibility(_localVoiceChat.ConnectedPeerCount > 0);
            NetworkStatusText.Text = "● Локальный сервер запущен";
            NetworkStatusText.Foreground = System.Windows.Media.Brushes.LightGreen;
            CallStatusText.Text = $"Ожидание участников на порту {Port}";
            PeerNameText.Text = "Ты — ведущий звонка";
            PeerDetailsText.Text = "Участники из той же локальной сети могут подключиться по твоему IPv4.";
            StatusText.Text = "Локальный голосовой сервер запущен. Для интернета потребуется проброс порта на роутере.";
        }
        catch (Exception ex)
        {
            _localVoiceChat = null;
            StatusText.Text = $"Не удалось запустить локальный сервер: {ex.Message}";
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
                throw new IOException("Не получено имя пользователя.");

            var peerName = hello[6..];
            Dispatcher.Invoke(() =>
            {
                PeerNameText.Text = peerName;
                PeerDetailsText.Text = $"Подключён: {client.Client.RemoteEndPoint}";
                CallStatusText.Text = "Соединение установлено";
                SetVoiceUiVisibility(true);
                StatusText.Text = $"Пользователь {peerName} подключился!";
                NetworkStatusText.Text = "в—Џ  Пользователь подключён";
            });

            await _writer.WriteLineAsync("WELCOME");
            while (await reader.ReadLineAsync() is not null) { }
        }
        catch (Exception ex)
        {
            Dispatcher.Invoke(() => StatusText.Text = $"Соединение завершено: {ex.Message}");
        }
        finally
        {
            if (ReferenceEquals(_client, client))
            {
                _client = null;
                _writer = null;
                Dispatcher.Invoke(() =>
                {
                    PeerNameText.Text = "Пока никто не подключён";
                    PeerDetailsText.Text = "Здесь появится информация о подключении.";
                    CallStatusText.Text = "Ожидание соединения";
                    SetVoiceUiVisibility(false);
                    NetworkStatusText.Text = _listener == null ? "в—Џ  Не подключён" : "в—Џ  Ожидает подключения";
                });
            }
            client.Close();
        }
    }

    private async void ConnectButton_Click(object sender, RoutedEventArgs e)
    {
        if (_localVoiceChat != null || _relaySocket != null)
        {
            StatusText.Text = "Сначала отключись от текущего соединения.";
            return;
        }
        var ip = IpAddressBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(ip))
        {
            StatusText.Text = "Укажи IP-адрес компьютера ведущего.";
            return;
        }
        try
        {
            StatusText.Text = $"Подключаюсь к локальному серверу {ip}:{Port}...";
            _localVoiceChat = await LocalLanVoiceService.JoinAsync(ip, Port, _selectedInputDeviceIndex);
            _localVoiceChat.PeerCountChanged += LocalVoicePeerCountChanged;
            SetVoiceUiVisibility(_localVoiceChat.ConnectedPeerCount > 0);
            NetworkStatusText.Text = "● Подключено к локальному серверу";
            NetworkStatusText.Foreground = System.Windows.Media.Brushes.LightGreen;
            PeerNameText.Text = "Локальный голосовой звонок";
            PeerDetailsText.Text = $"Сервер: {ip}:{Port}";
            CallStatusText.Text = "Голосовое соединение активно";
            StatusText.Text = "Подключено. Включи микрофон.";
        }
        catch (Exception ex)
        {
            _localVoiceChat = null;
            StatusText.Text = $"Не удалось подключиться: {ex.Message}";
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
                    NetworkStatusText.Text = "в—Џ  Не подключён";
                    PeerNameText.Text = "Пока никто не подключён";
                    PeerDetailsText.Text = "Соединение закрыто.";
                    CallStatusText.Text = "Ожидание соединения";
                    SetVoiceUiVisibility(false);
                    StatusText.Text = "Собеседник отключился.";
                });
            }
            client.Close();
        }
    }

    private async void ConnectInternetButton_Click(object sender, RoutedEventArgs e)
    {
        if (_client != null || _listener != null || _localVoiceChat != null || _relaySocket != null)
        {
            StatusText.Text = "Сначала заверши текущее локальное или интернет-соединение.";
            return;
        }

        var roomPhrase = RoomIdBox.Text.Normalize(NormalizationForm.FormKC).Trim().ToUpperInvariant();
        if (string.IsNullOrWhiteSpace(roomPhrase))
        {
            StatusText.Text = "Укажи кодовую фразу комнаты.";
            return;
        }

        var room = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(roomPhrase))).ToLowerInvariant();
        await JoinRoomAsync(room, RoomIdBox.Text.Trim());
    }

    private async Task JoinRoomAsync(string roomId, string displayName)
    {
        if (_relaySocket != null || _client != null || _listener != null || _localVoiceChat != null)
        {
            Dispatcher.Invoke(() => StatusText.Text = "Сначала заверши текущий звонок.");
            return;
        }

        var address = RelayAddressBox.Text.Trim().TrimEnd('/');
        if (!Uri.TryCreate(address, UriKind.Absolute, out var serverUri) ||
            (serverUri.Scheme != "ws" && serverUri.Scheme != "wss"))
        {
            Dispatcher.Invoke(() => StatusText.Text = "Неверный адрес сервера сигнализации.");
            return;
        }

        try
        {
            var builder = new UriBuilder(serverUri)
            {
                Path = $"/ws/{Uri.EscapeDataString(roomId)}/{Uri.EscapeDataString(_friendCode)}"
            };
            var socket = new ClientWebSocket();
            _relaySocket = socket;
            Dispatcher.Invoke(() => StatusText.Text = $"Подключаюсь к комнате «{displayName}»...");
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            await socket.ConnectAsync(builder.Uri, timeout.Token);

            _webrtc = new WebRtcPeerService(_friendCode, SendWebRtcSignalAsync, _selectedInputDeviceIndex, _selectedOutputDeviceIndex);
            _webrtc.FilePacketReceived += (participantId, packet) => Dispatcher.BeginInvoke(new Action(() => ReceiveFileOffer(participantId, packet)));
            _webrtc.StatusChanged += message => Dispatcher.Invoke(() => StatusText.Text = message);
            _webrtc.SpeakingChanged += (participantId, speaking) =>
                Dispatcher.BeginInvoke(new Action(() => SetParticipantSpeaking(participantId, speaking)));
            _webrtc.ScreenFrameReceived += (participantId, frame) =>
                Dispatcher.BeginInvoke(new Action(() => ShowScreenFrame(participantId, frame)));
            _participantNames.Clear();
            _participantNames[_friendCode] = _profileName;
            _roomParticipants.Clear();
            _roomParticipants.Add(_friendCode);

            await SendRoomTextAsync("PROFILE|" + _profileName.Replace("|", ""));
            if (_myAvatarBytes is { Length: > 0 })
                await SendRoomTextAsync("AVATAR|" + _friendCode + "|" + Convert.ToBase64String(_myAvatarBytes));
            Dispatcher.Invoke(() =>
            {
                NetworkStatusText.Text = "● В сети";
                NetworkStatusText.Foreground = Brushes.LightGreen;
                ProfileStatusText.Text = "В голосовой комнате";
                SetVoiceUiVisibility(true);
                ConnectedServerPanel.Visibility = Visibility.Visible;
                DisconnectCallButton.Visibility = Visibility.Visible;
                MainTabs.SelectedIndex = 1;
                ConnectedServerNameText.Text = displayName;
                VoiceRoomTitleText.Text = "Голосовая связь подключена";
                VoiceRoomSubtitleText.Text = displayName;
                ChatRoomNameText.Text = displayName;
                LoadRoomHistory(roomId);
                ConnectedServerStatusText.Text = "Подключено · ожидаем участников";
                PeerNameText.Text = $"Комната: {displayName}";
                PeerDetailsText.Text = $"Сервер сигнализации: {serverUri.Host}";
                CallStatusText.Text = "WebSocket-соединение установлено";
                StatusText.Text = $"Подключено к комнате «{displayName}».";
                RoomIdBox.Text = "";
                RefreshParticipants();
            });
            StartHostQualityMonitor();
            _ = ReceiveRelayMessagesAsync(socket);
        }
        catch (Exception ex)
        {
            if (_relaySocket != null) { _relaySocket.Dispose(); _relaySocket = null; }
            Dispatcher.Invoke(() =>
            {
                SetVoiceUiVisibility(false);
                NetworkStatusText.Text = "● Не подключён";
                NetworkStatusText.Foreground = Brushes.Orange;
                StatusText.Text = $"Не удалось подключиться к комнате: {ex.Message}";
            });
        }
    }

    private async Task SendRoomTextAsync(string text)
    {
        var socket = _relaySocket;
        if (socket == null || socket.State != WebSocketState.Open) return;
        var payload = Encoding.UTF8.GetBytes(text);
        await _relaySendLock.WaitAsync();
        try
        {
            if (socket.State == WebSocketState.Open)
                await socket.SendAsync(payload, WebSocketMessageType.Text, true, CancellationToken.None);
        }
        finally { _relaySendLock.Release(); }
    }

    private async Task SendWebRtcSignalAsync(string targetId, string signalJson)
    {
        var socket = _relaySocket;
        if (socket == null || socket.State != WebSocketState.Open) return;
        var payload = Encoding.UTF8.GetBytes($"SIGNAL|{targetId}|{signalJson}");
        await _relaySendLock.WaitAsync();
        try
        {
            if (socket.State == WebSocketState.Open)
                await socket.SendAsync(payload, WebSocketMessageType.Text, true, CancellationToken.None);
        }
        finally { _relaySendLock.Release(); }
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
                    continue; // WebRTC media is sent peer-to-peer, never through the relay.

                var text = Encoding.UTF8.GetString(payload);
                if (text.StartsWith("PEERS|"))
                {
                    var peers = text[6..].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                    foreach (var peerId in peers)
                        await _webrtc!.CreateOfferAsync(peerId);
                    Dispatcher.Invoke(() =>
                    {
                        foreach (var id in peers) _roomParticipants.Add(id);
                        RefreshParticipants();
                        PeerNameText.Text = $"Комната: {RoomIdBox.Text.Trim()}";
                        PeerDetailsText.Text = "Устанавливаем прямые WebRTC-соединения...";
                        ConnectedServerStatusText.Text = $"Участников: {_roomParticipants.Count}";
                        StatusText.Text = peers.Length == 0 ? "Комната создана. Ждём друзей." : $"Найдено участников: {peers.Length}. Создаём P2P-соединения.";
                    });
                }
                else if (text.StartsWith("PONG|"))
                {
                    if (long.TryParse(text[5..], out var sentTicks) && sentTicks == _lastHostPingTicks)
                    {
                        var rtt = TimeSpan.FromTicks(DateTime.UtcNow.Ticks - sentTicks).TotalMilliseconds;
                        await SendRoomTextAsync("HOST_METRIC|" + rtt.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture));
                        Dispatcher.BeginInvoke(new Action(() => UpdateHostStatus()));
                    }
                }
                else if (text.StartsWith("HOST|"))
                {
                    var parts = text.Split('|', 3);
                    if (parts.Length == 3)
                    {
                        Dispatcher.Invoke(() =>
                        {
                            _currentRoomHostId = parts[1];
                            _roomHostMode = parts[2] == "manual" ? "manual" : "auto";
                            UpdateHostStatus();
                        });
                    }
                }
                else if (text.StartsWith("SIGNAL|"))
                {
                    var first = text.IndexOf('|', 7);
                    if (first > 7)
                    {
                        var fromId = text[7..first];
                        var signalJson = text[(first + 1)..];
                        await _webrtc!.HandleSignalAsync(fromId, signalJson);
                    }
                }
                else if (text.StartsWith("PROFILE|"))
                {
                    var first = text.IndexOf('|', 8);
                    if (first > 8)
                    {
                        var peerId = text[8..first];
                        var peerName = text[(first + 1)..];
                        Dispatcher.Invoke(() =>
                        {
                            _participantNames[peerId] = peerName;
                            RefreshParticipants();
                        });
                    }
                }
                else if (text.StartsWith("AVATAR|"))
                {
                    var separator = text.IndexOf('|', 7);
                    if (separator > 7 && text.Length <= 60 * 1024)
                    {
                        var peerId = text[7..separator];
                        try
                        {
                            var bytes = Convert.FromBase64String(text[(separator + 1)..]);
                            if (bytes.Length <= 45 * 1024)
                            {
                                Dispatcher.Invoke(() =>
                                {
                                    if (bytes.Length == 0)
                                        _participantAvatarBytes.Remove(peerId);
                                    else
                                        _participantAvatarBytes[peerId] = bytes;
                                    RefreshParticipants();
                                });
                            }
                        }
                        catch (FormatException) { }
                    }
                }
                else if (text.StartsWith("CHAT|"))
                {
                    var first = text.IndexOf('|', 5);
                    if (first > 5)
                    {
                        var sender = text[5..first];
                        var messageText = text[(first + 1)..];
                        Dispatcher.Invoke(() => AddChatMessage(sender, messageText));
                    }
                }
                else if (text.StartsWith("JOIN|"))
                {
                    var peerId = text[5..];
                    Dispatcher.Invoke(() =>
                    {
                        _roomParticipants.Add(peerId);
                        if (!_participantNames.ContainsKey(peerId)) _participantNames[peerId] = FindFriendName(peerId) ?? peerId[..Math.Min(8, peerId.Length)];
                        RefreshParticipants();
                        ConnectedServerStatusText.Text = $"Участников: {_roomParticipants.Count}";
                        PeerNameText.Text = $"Комната: {RoomIdBox.Text.Trim()}";
                        PeerDetailsText.Text = "Новый участник подключился. Он инициирует прямое соединение.";
                        StatusText.Text = $"В комнате появился участник: {peerId}";
                    });
                }
                else if (text.StartsWith("LEAVE|"))
                {
                    Dispatcher.Invoke(() =>
                    {
                        _roomParticipants.Remove(text[6..]);
                        if (_currentRoomHostId == text[6..]) _currentRoomHostId = "";
                        _participantNames.Remove(text[6..]);
                        SetParticipantSpeaking(text[6..], false);
                        RefreshParticipants();
                        ConnectedServerStatusText.Text = $"Участников: {_roomParticipants.Count}";
                        PeerNameText.Text = $"Комната: {RoomIdBox.Text.Trim()}";
                        PeerDetailsText.Text = "Другой участник отключился.";
                        StatusText.Text = "Участник покинул комнату.";
                    });
                }
            }
        }
        catch (Exception ex)
        {
            Dispatcher.Invoke(() => StatusText.Text = $"Связь с сервером прервана: {ex.Message}");
        }
        finally
        {
            if (ReferenceEquals(_relaySocket, socket))
            {
                _hostPingTimer?.Stop();
                _hostPingTimer = null;
                _currentRoomHostId = "";
                _relaySocket = null;
                Dispatcher.Invoke(() =>
                {
                    NetworkStatusText.Text = _presenceSocket?.State == WebSocketState.Open ? "● На связи" : "● Не подключён";
                    NetworkStatusText.Foreground = _presenceSocket?.State == WebSocketState.Open ? Brushes.LightGreen : Brushes.Orange;
                    ProfileStatusText.Text = _presenceSocket?.State == WebSocketState.Open ? "Готов принимать звонки" : "Не в сети";
                    CallStatusText.Text = "Соединение с сервером закрыто";
                    SetVoiceUiVisibility(false);
                    DisconnectCallButton.Visibility = Visibility.Collapsed;
                    ConnectedServerPanel.Visibility = Visibility.Collapsed;
                    _roomParticipants.Clear();
                    _speakingParticipants.Clear();
                    RefreshParticipants();
                });
            }
            socket.Dispose();
        }
    }

    private void StartHostQualityMonitor()
    {
        _hostPingTimer?.Stop();
        _hostPingTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        _hostPingTimer.Tick += async (_, _) =>
        {
            if (_relaySocket?.State != WebSocketState.Open) return;
            _lastHostPingTicks = DateTime.UtcNow.Ticks;
            await SendRoomTextAsync("PING|" + _lastHostPingTicks);
        };
        _hostPingTimer.Start();
        _ = SendRoomTextAsync("PING|" + (_lastHostPingTicks = DateTime.UtcNow.Ticks));
    }

    private void UpdateHostStatus()
    {
        var hostName = _participantNames.TryGetValue(_currentRoomHostId, out var name)
            ? name : (_currentRoomHostId == _friendCode ? _profileName : _currentRoomHostId);
        VoiceRoomSubtitleText.Text = string.IsNullOrEmpty(_currentRoomHostId)
            ? "Выбор сервера комнаты..."
            : $"Сервер комнаты: {hostName} · {(_roomHostMode == "auto" ? "авто" : "вручную")}";
        HostSettingsButton.ToolTip = $"Сервер комнаты: {hostName}. Нажми для настроек.";
    }

    private void HostSettingsButton_Click(object sender, RoutedEventArgs e)
    {
        if (_relaySocket?.State != WebSocketState.Open) return;
        var dialog = new Window
        {
            Title = "Управление сервером комнаты",
            Width = 430,
            Height = 390,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = this,
            ResizeMode = ResizeMode.NoResize,
            Background = new SolidColorBrush(Color.FromRgb(32, 33, 39)),
            Foreground = Brushes.White
        };
        var panel = new StackPanel { Margin = new Thickness(22) };
        var currentName = _participantNames.TryGetValue(_currentRoomHostId, out var saved)
            ? saved : (_currentRoomHostId == _friendCode ? _profileName : _currentRoomHostId);
        panel.Children.Add(new TextBlock { Text = "Текущий координатор комнаты", Foreground = Brushes.LightGray, FontSize = 12 });
        panel.Children.Add(new TextBlock { Text = string.IsNullOrEmpty(_currentRoomHostId) ? "Определяется..." : currentName,
            FontSize = 19, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 5, 0, 15) });
        panel.Children.Add(new TextBlock { Text = "Режим выбора", Foreground = Brushes.LightGray, FontSize = 12 });
        var mode = new ComboBox { Margin = new Thickness(0, 6, 0, 14), Padding = new Thickness(7), Background = Brushes.White, Foreground = Brushes.Black };
        mode.Items.Add(new ComboBoxItem { Content = "Автоматически — лучший ping до Render", Tag = "auto" });
        mode.Items.Add(new ComboBoxItem { Content = "Вручную — выбрать участника", Tag = "manual" });
        mode.SelectedIndex = _roomHostMode == "manual" ? 1 : 0;
        panel.Children.Add(mode);
        panel.Children.Add(new TextBlock { Text = "Назначить координатором", Foreground = Brushes.LightGray, FontSize = 12 });
        var participants = new ComboBox { Margin = new Thickness(0, 6, 0, 16), Padding = new Thickness(7), Background = Brushes.White, Foreground = Brushes.Black };
        foreach (var id in _roomParticipants)
        {
            var display = _participantNames.TryGetValue(id, out var participantName) ? participantName : id;
            participants.Items.Add(new ComboBoxItem { Content = id == _friendCode ? display + " (вы)" : display, Tag = id });
            if (id == _currentRoomHostId) participants.SelectedIndex = participants.Items.Count - 1;
        }
        panel.Children.Add(participants);
        var note = new TextBlock
        {
            Text = "Автовыбор сравнивает задержку до сервера сигнализации Render. Это пока не измерение скорости отдачи и не перенос голосового трафика через выбранный ПК. Управлять выбором может только текущий координатор комнаты.",
            TextWrapping = TextWrapping.Wrap, Foreground = Brushes.Gray, FontSize = 11, Margin = new Thickness(0, 0, 0, 14)
        };
        panel.Children.Add(note);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var apply = new Button { Content = "Применить", Padding = new Thickness(16, 8, 16, 8), Background = new SolidColorBrush(Color.FromRgb(88, 101, 242)), Foreground = Brushes.White, BorderThickness = new Thickness(0) };
        apply.IsEnabled = _currentRoomHostId == _friendCode;
        if (!apply.IsEnabled) apply.ToolTip = "Изменять режим и передавать роль может только текущий координатор комнаты.";
        apply.Click += async (_, _) =>
        {
            var selectedMode = (mode.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "auto";
            await SendRoomTextAsync("HOST_MODE|" + selectedMode);
            if (selectedMode == "manual" && participants.SelectedItem is ComboBoxItem item && item.Tag is string id)
                await SendRoomTextAsync("HOST_SET|" + id);
            dialog.Close();
        };
        var cancel = new Button { Content = "Закрыть", Padding = new Thickness(16, 8, 16, 8), Margin = new Thickness(8, 0, 0, 0) };
        cancel.Click += (_, _) => dialog.Close();
        buttons.Children.Add(apply);
        buttons.Children.Add(cancel);
        panel.Children.Add(buttons);
        dialog.Content = panel;
        dialog.ShowDialog();
    }

    private async void DisconnectButton_Click(object sender, RoutedEventArgs e)
    {
        try { _writer?.WriteLine("BYE"); } catch { }
        _client?.Close();
        _client = null;
        _writer = null;
        if (_localVoiceChat != null)
        {
            _localVoiceChat.PeerCountChanged -= LocalVoicePeerCountChanged;
            await _localVoiceChat.DisposeAsync();
            _localVoiceChat = null;
        }
        if (_webrtc != null) { await _webrtc.DisposeAsync(); _webrtc = null; }
        _hostPingTimer?.Stop();
        _hostPingTimer = null;
        _currentRoomHostId = "";
        _microphoneEnabled = false;
        _isDeafened = false;
        SetVoiceUiVisibility(false);
        UpdateMicrophoneAppearance();
        DisconnectCallButton.Visibility = Visibility.Collapsed;
        MicSettingsPopup.IsOpen = false;
        StopScreenShare();
        MicrophoneButton.Content = "Микрофон: выкл.";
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
        NetworkStatusText.Text = "● Не подключён";
        NetworkStatusText.Foreground = Brushes.Orange;
        ProfileStatusText.Text = "Не в сети";
        ConnectedServerPanel.Visibility = Visibility.Collapsed;
        VoiceRoomTitleText.Text = "Голосовая связь";
        VoiceRoomSubtitleText.Text = "Ожидание участников";
        ChatRoomNameText.Text = "Сообщения комнаты";
        DisconnectCallButton.Visibility = Visibility.Collapsed;
        _roomParticipants.Clear();
        _speakingParticipants.Clear();
        RefreshParticipants();
        PeerNameText.Text = "Пока никто не подключён";
        PeerDetailsText.Text = "Соединение закрыто.";
        CallStatusText.Text = "Ожидание соединения";
        StatusText.Text = "Соединение остановлено.";
    }

    private void StopServer()
    {
        _serverCts?.Cancel();
        _listener?.Stop();
        _listener = null;
        _serverCts?.Dispose();
        _serverCts = null;
    }

    private async void MicrophoneButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isDeafened) { StatusText.Text = "Сначала включи звук кнопкой наушников."; return; }
        if (_localVoiceChat == null && _webrtc == null && (_relaySocket?.State != WebSocketState.Open || _voiceChat == null))
        {
            StatusText.Text = "Сначала подключись к звонку.";
            return;
        }
        try
        {
            if (!_microphoneEnabled)
            {
                if (_localVoiceChat != null) _localVoiceChat.StartMicrophone();
                else if (_webrtc != null) await _webrtc.StartMicrophoneAsync();
                else _voiceChat!.StartMicrophone();
                _microphoneEnabled = true;
                MicrophoneButton.Content = "Микрофон: вкл.";
                MicrophoneButton.Background = Brushes.ForestGreen;
                UpdateMicrophoneAppearance();
                StatusText.Text = "Микрофон включён. Для лучшего качества используй наушники.";
            }
            else
            {
                if (_localVoiceChat != null) _localVoiceChat.StopMicrophone();
                else if (_webrtc != null) await _webrtc.StopMicrophoneAsync();
                else _voiceChat!.StopMicrophone();
                _microphoneEnabled = false;
                MicrophoneButton.Content = "Микрофон: выкл.";
                UpdateMicrophoneAppearance();
                StatusText.Text = "Микрофон выключен.";
            }
        }
        catch (Exception ex)
        {
            _microphoneEnabled = false;
            UpdateMicrophoneAppearance();
            StatusText.Text = $"Не удалось включить микрофон: {ex.Message}";
        }
    }



    private static string LoadOrCreateFriendCode()
    {
        try
        {
            if (File.Exists(FriendCodeFilePath))
            {
                var existing = File.ReadAllText(FriendCodeFilePath).Trim();
                if (existing.Length == 32 && existing.All(Uri.IsHexDigit)) return existing.ToLowerInvariant();
            }
            Directory.CreateDirectory(Path.GetDirectoryName(FriendCodeFilePath)!);
            var code = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
            File.WriteAllText(FriendCodeFilePath, code, Encoding.UTF8);
            return code;
        }
        catch
        {
            return Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        }
    }

    private static List<FriendContact> LoadFriends()
    {
        try
        {
            if (!File.Exists(FriendsFilePath)) return new();
            return JsonSerializer.Deserialize<List<FriendContact>>(File.ReadAllText(FriendsFilePath)) ?? new();
        }
        catch { return new(); }
    }

    private void SaveFriends()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FriendsFilePath)!);
        File.WriteAllText(FriendsFilePath, JsonSerializer.Serialize(_friends, new JsonSerializerOptions { WriteIndented = true }), Encoding.UTF8);
    }

    private string? FindFriendName(string id) => _friends.FirstOrDefault(friend => friend.Id == id)?.Name;

    private async Task ConnectPresenceAsync()
    {
        if (_presenceSocket?.State == WebSocketState.Open) return;
        try
        {
            var address = RelayAddressBox.Text.Trim().TrimEnd('/');
            if (!Uri.TryCreate(address, UriKind.Absolute, out var baseUri)) return;
            var builder = new UriBuilder(baseUri) { Path = "/presence/" + Uri.EscapeDataString(_friendCode) };
            var socket = new ClientWebSocket();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            await socket.ConnectAsync(builder.Uri, timeout.Token);
            _presenceSocket = socket;
            NetworkStatusText.Text = "● На связи";
            NetworkStatusText.Foreground = Brushes.LightGreen;
            ProfileStatusText.Text = "Готов принимать звонки";
            _ = ReceivePresenceMessagesAsync(socket);
        }
        catch (Exception ex)
        {
            NetworkStatusText.Text = "● Нет связи с сервером";
            NetworkStatusText.Foreground = Brushes.Orange;
            ProfileStatusText.Text = "Звонки по друзьям недоступны";
            StatusText.Text = "Не удалось подключить список друзей: " + ex.Message;
        }
    }

    private async Task ReceivePresenceMessagesAsync(ClientWebSocket socket)
    {
        var buffer = new byte[8 * 1024];
        try
        {
            while (socket.State == WebSocketState.Open)
            {
                using var message = new MemoryStream();
                WebSocketReceiveResult result;
                do
                {
                    result = await socket.ReceiveAsync(buffer, CancellationToken.None);
                    if (result.MessageType == WebSocketMessageType.Close) return;
                    message.Write(buffer, 0, result.Count);
                } while (!result.EndOfMessage);

                var text = Encoding.UTF8.GetString(message.ToArray());
                if (text.StartsWith("READY|"))
                {
                    Dispatcher.Invoke(() =>
                    {
                        NetworkStatusText.Text = "● На связи";
                        NetworkStatusText.Foreground = Brushes.LightGreen;
                        ProfileStatusText.Text = "Готов принимать звонки";
                    });
                }
                else if (text.StartsWith("OFFLINE|"))
                {
                    Dispatcher.Invoke(() => StatusText.Text = "Друг сейчас не в сети. Позвонить не удалось.");
                }
                else if (text.StartsWith("CALL|"))
                {
                    var parts = text.Split('|', 4);
                    if (parts.Length != 4) continue;
                    var callerId = parts[1];
                    var roomId = parts[2];
                    var callerName = parts[3];
                    var decision = await Dispatcher.InvokeAsync(() =>
                    {
                        if (_relaySocket != null)
                        {
                            MessageBox.Show(this, "Сначала заверши текущий звонок.", "Входящий звонок", MessageBoxButton.OK, MessageBoxImage.Information);
                            return MessageBoxResult.No;
                        }
                        return MessageBox.Show(this, $"{callerName} звонит тебе.\n\nПринять звонок?", "Входящий звонок KIRI Voice", MessageBoxButton.YesNo, MessageBoxImage.Question);
                    });
                    if (decision == MessageBoxResult.Yes)
                        await JoinRoomAsync(roomId, "Звонок от " + callerName);
                }
            }
        }
        catch (Exception ex)
        {
            Dispatcher.Invoke(() => StatusText.Text = "Связь со списком друзей прервана: " + ex.Message);
        }
        finally
        {
            if (ReferenceEquals(_presenceSocket, socket))
            {
                _presenceSocket = null;
                Dispatcher.Invoke(() =>
                {
                    NetworkStatusText.Text = "● Не в сети";
                    NetworkStatusText.Foreground = Brushes.Orange;
                    ProfileStatusText.Text = "Нет связи для входящих звонков";
                });
            }
            socket.Dispose();
        }
    }

    private async Task SendPresenceTextAsync(string text)
    {
        var socket = _presenceSocket;
        if (socket == null || socket.State != WebSocketState.Open)
            throw new InvalidOperationException("Нет соединения со службой друзей. Попробуй переподключиться.");
        var payload = Encoding.UTF8.GetBytes(text);
        await _presenceSendLock.WaitAsync();
        try
        {
            if (socket.State == WebSocketState.Open)
                await socket.SendAsync(payload, WebSocketMessageType.Text, true, CancellationToken.None);
        }
        finally { _presenceSendLock.Release(); }
    }

    private void CopyFriendCodeButton_Click(object sender, RoutedEventArgs e)
    {
        Clipboard.SetText(_friendCode);
        StatusText.Text = "Твой код друга скопирован. Отправь его знакомому.";
    }


    private void OpenAddFriendPanelButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Window
        {
            Title = "Добавить друга или войти в комнату", Width = 430, Height = 270,
            Owner = this, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ResizeMode = ResizeMode.NoResize, Background = new SolidColorBrush(Color.FromRgb(30, 31, 37)),
            Foreground = Brushes.White
        };
        var panel = new StackPanel { Margin = new Thickness(18) };
        panel.Children.Add(new TextBlock { Text = "ID ДРУГА", Foreground = Brushes.Gray, FontSize = 10, FontWeight = FontWeights.Bold });
        var friendId = new TextBox { Margin = new Thickness(0, 6, 0, 10), Padding = new Thickness(9), Background = new SolidColorBrush(Color.FromRgb(23, 24, 29)), Foreground = Brushes.White };
        panel.Children.Add(friendId);
        var add = new Button { Content = "Добавить друга", Padding = new Thickness(12, 7, 12, 7), HorizontalAlignment = HorizontalAlignment.Left };
        add.Click += (_, _) => { AddFriendByCode(friendId.Text); if (_friends.Any(f => f.Id == friendId.Text.Trim().ToLowerInvariant())) dialog.Close(); };
        panel.Children.Add(add);
        panel.Children.Add(new TextBlock { Text = "ИЛИ ПОДКЛЮЧИТЬСЯ ПО КОДОВОМУ СЛОВУ", Foreground = Brushes.Gray, FontSize = 10, FontWeight = FontWeights.Bold, Margin = new Thickness(0, 18, 0, 0) });
        var phrase = new TextBox { Margin = new Thickness(0, 6, 0, 10), Padding = new Thickness(9), Background = new SolidColorBrush(Color.FromRgb(23, 24, 29)), Foreground = Brushes.White };
        panel.Children.Add(phrase);
        var connect = new Button { Content = "Подключиться", Padding = new Thickness(12, 7, 12, 7), HorizontalAlignment = HorizontalAlignment.Left };
        connect.Click += (_, _) => { RoomIdBox.Text = phrase.Text; dialog.Close(); ConnectInternetButton_Click(this, new RoutedEventArgs()); };
        panel.Children.Add(connect);
        dialog.Content = panel;
        dialog.ShowDialog();
    }

    private void AddFriendButton_Click(object sender, RoutedEventArgs e)
    {
        AddFriendByCode(FriendCodeInput.Text);
    }

    private void AddParticipantFriendButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button button && button.Tag is string id)
            AddFriendByCode(id, _participantNames.TryGetValue(id, out var participantName) ? participantName : id[..Math.Min(8, id.Length)]);
    }

    private void AddFriendByCode(string rawCode, string? suggestedName = null)
    {
        var id = rawCode.Trim().ToLowerInvariant();
        if (id.Length != 32 || !id.All(Uri.IsHexDigit))
        {
            StatusText.Text = "Код друга должен состоять из 32 шестнадцатеричных символов.";
            return;
        }
        if (id == _friendCode)
        {
            StatusText.Text = "Это твой собственный код.";
            return;
        }
        if (_friends.Any(friend => friend.Id == id))
        {
            StatusText.Text = "Этот друг уже есть в списке.";
            return;
        }

        var name = suggestedName ?? id[..8];
        var dialog = new Window { Title = "Имя друга", Width = 340, Height = 160,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Owner = this,
            Background = new SolidColorBrush(Color.FromRgb(34, 37, 45)), Foreground = Brushes.White };
        var panel = new StackPanel { Margin = new Thickness(16) };
        panel.Children.Add(new TextBlock { Text = "Как его подписать?", Margin = new Thickness(0, 0, 0, 8) });
        var nameBox = new TextBox { Text = name, Padding = new Thickness(8) };
        panel.Children.Add(nameBox);
        var save = new Button { Content = "Сохранить друга", Padding = new Thickness(10, 6, 10, 6), Margin = new Thickness(0, 12, 0, 0), IsDefault = true };
        save.Click += (_, _) =>
        {
            var label = nameBox.Text.Trim();
            if (string.IsNullOrWhiteSpace(label) || label.Length > 32)
            {
                MessageBox.Show(dialog, "Имя должно содержать от 1 до 32 символов.");
                return;
            }
            _friends.Add(new FriendContact(id, label));
            try { SaveFriends(); }
            catch (Exception ex) { _friends.RemoveAll(friend => friend.Id == id); MessageBox.Show(dialog, ex.Message); return; }
            RefreshFriends();
            RefreshParticipants();
            FriendCodeInput.Clear();
            dialog.Close();
            StatusText.Text = $"Друг «{label}» сохранён.";
        };
        panel.Children.Add(save);
        dialog.Content = panel;
        dialog.ShowDialog();
    }

    private void RefreshFriends()
    {
        if (FriendsPanel == null) return;
        FriendsPanel.Children.Clear();
        foreach (var friend in _friends.OrderBy(friend => friend.Name, StringComparer.CurrentCultureIgnoreCase))
        {
            var row = new Border { Background = new SolidColorBrush(Color.FromRgb(41, 45, 55)),
                CornerRadius = new CornerRadius(8), Padding = new Thickness(8), Margin = new Thickness(0, 0, 0, 6) };
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var label = new StackPanel();
            label.Children.Add(new TextBlock { Text = friend.Name, Foreground = Brushes.White, FontSize = 12, FontWeight = FontWeights.SemiBold });
            label.Children.Add(new TextBlock { Text = friend.Id[..8], Foreground = Brushes.Gray, FontSize = 9 });
            Grid.SetColumn(label, 0);
            grid.Children.Add(label);
            var call = new Button { Content = "Позвонить", Tag = friend.Id, Padding = new Thickness(7, 5, 7, 5), FontSize = 10 };
            call.Click += CallFriendButton_Click;
            Grid.SetColumn(call, 1);
            grid.Children.Add(call);
            row.Child = grid;
            FriendsPanel.Children.Add(row);
        }
        if (_friends.Count == 0)
            FriendsPanel.Children.Add(new TextBlock { Text = "Пока нет друзей. Обменяйтесь кодами.", Foreground = Brushes.Gray, FontSize = 11, TextWrapping = TextWrapping.Wrap });
    }

    private async void CallFriendButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || button.Tag is not string targetId) return;
        if (_relaySocket != null || _client != null || _listener != null || _localVoiceChat != null)
        {
            StatusText.Text = "Сначала заверши текущий звонок.";
            return;
        }
        try
        {
            if (_presenceSocket?.State != WebSocketState.Open)
                await ConnectPresenceAsync();
            var roomId = Convert.ToHexString(SHA256.HashData(RandomNumberGenerator.GetBytes(32))).ToLowerInvariant();
            var friendName = FindFriendName(targetId) ?? "друг";
            await SendPresenceTextAsync($"CALL|{targetId}|{roomId}|{_profileName.Replace("|", "")}");
            await JoinRoomAsync(roomId, "Звонок: " + friendName);
        }
        catch (Exception ex)
        {
            StatusText.Text = "Не удалось начать звонок: " + ex.Message;
        }
    }

    private sealed record FriendContact(string Id, string Name);

    private static string LoadProfileName()
    {
        try
        {
            if (File.Exists(ProfileFilePath))
            {
                var value = File.ReadAllText(ProfileFilePath, Encoding.UTF8).Trim();
                if (!string.IsNullOrWhiteSpace(value)) return value;
            }
        }
        catch { }
        return "Пользователь";
    }

    private void SaveProfileName(string value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(ProfileFilePath)!);
        File.WriteAllText(ProfileFilePath, value, Encoding.UTF8);
    }

    private void ProfileNameText_MouseLeftButtonUp(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        try
        {
            Clipboard.SetText(_friendCode);
            StatusText.Text = "Твой ID друга скопирован.";
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Не удалось скопировать ID: {ex.Message}";
        }
    }

    private void UpdateMicrophoneAppearance()
    {
        var brush = _microphoneEnabled
            ? new SolidColorBrush(Color.FromRgb(55, 145, 95))
            : new SolidColorBrush(Color.FromRgb(190, 55, 65));
        ProfileMicButton.Background = brush;
        MicrophoneButton.Background = brush;
        if (RoomMicButton != null)
        {
            RoomMicButton.Background = brush;
            RoomMicButton.IsEnabled = !_isDeafened;
        }
        ProfileMicButton.IsEnabled = !_isDeafened;
    }

    private void LocalVoicePeerCountChanged(int count)
    {
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (_localVoiceChat == null) return;
            if (count <= 0 && _microphoneEnabled)
            {
                _localVoiceChat.StopMicrophone();
                _microphoneEnabled = false;
                MicrophoneButton.Content = "Микрофон: выкл.";
            }
            SetVoiceUiVisibility(count > 0);
        }));
    }

    private void SetVoiceUiVisibility(bool visible)
    {
        var visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        VoiceChatPanel.Visibility = visibility;
        ProfileMicButton.Visibility = visibility;
        ProfileDeafenButton.Visibility = visibility;
        DisconnectCallButton.Visibility = visibility;
        if (!visible)
        {
            _isDeafened = false;
            _webrtc?.SetDeafened(false);
            _localVoiceChat?.SetDeafened(false);
            _voiceChat?.SetDeafened(false);
        }
        UpdateMicrophoneAppearance();
        UpdateDeafenAppearance();
    }

    private void UpdateDeafenAppearance()
    {
        if (ProfileDeafenButton == null) return;
        ProfileDeafenButton.Background = _isDeafened
            ? new SolidColorBrush(Color.FromRgb(190, 55, 65))
            : new SolidColorBrush(Color.FromRgb(55, 58, 68));
        ProfileDeafenButton.Content = "🎧";
        ProfileDeafenButton.ToolTip = _isDeafened
            ? "Включить звук (микрофон останется выключенным)"
            : "Отключить звук и микрофон";
    }

    private async void DeafenButton_Click(object sender, RoutedEventArgs e)
    {
        if (_relaySocket?.State != WebSocketState.Open && _localVoiceChat == null && _voiceChat == null)
            return;

        var shouldDeafen = !_isDeafened;
        try
        {
            if (shouldDeafen && _microphoneEnabled)
            {
                if (_localVoiceChat != null) _localVoiceChat.StopMicrophone();
                else if (_webrtc != null) await _webrtc.StopMicrophoneAsync();
                else if (_voiceChat != null) _voiceChat.StopMicrophone();
                _microphoneEnabled = false;
                MicrophoneButton.Content = "Микрофон: выкл.";
            }

            _isDeafened = shouldDeafen;
            _webrtc?.SetDeafened(_isDeafened);
            _localVoiceChat?.SetDeafened(_isDeafened);
            _voiceChat?.SetDeafened(_isDeafened);
            UpdateMicrophoneAppearance();
            UpdateDeafenAppearance();
            StatusText.Text = _isDeafened
                ? "Звук и микрофон отключены. Повторное нажатие включит звук, но микрофон останется выключенным."
                : "Звук включён. Микрофон по-прежнему выключен.";
        }
        catch (Exception ex)
        {
            StatusText.Text = "Не удалось изменить состояние звука: " + ex.Message;
        }
    }


    private void InitializeAudioPopup()
    {
        _loadingAudioDevices = true;
        InputDeviceCombo.Items.Clear();
        InputDeviceCombo.Items.Add(new ComboBoxItem { Content = "Устройство по умолчанию Windows", Tag = -1 });
        for (var i = 0; i < WaveIn.DeviceCount; i++)
            InputDeviceCombo.Items.Add(new ComboBoxItem { Content = WaveIn.GetCapabilities(i).ProductName, Tag = i });
        var inputIndex = Enumerable.Range(0, InputDeviceCombo.Items.Count)
            .FirstOrDefault(i => InputDeviceCombo.Items[i] is ComboBoxItem item && item.Tag is int index && index == _selectedInputDeviceIndex);
        InputDeviceCombo.SelectedIndex = inputIndex;

        OutputDeviceCombo.Items.Clear();
        OutputDeviceCombo.Items.Add(new ComboBoxItem { Content = "Устройство по умолчанию Windows", Tag = -1 });
        for (var i = 0; i < WaveOut.DeviceCount; i++)
            OutputDeviceCombo.Items.Add(new ComboBoxItem { Content = WaveOut.GetCapabilities(i).ProductName, Tag = i });
        var outputIndex = Enumerable.Range(0, OutputDeviceCombo.Items.Count)
            .FirstOrDefault(i => OutputDeviceCombo.Items[i] is ComboBoxItem item && item.Tag is int index && index == _selectedOutputDeviceIndex);
        OutputDeviceCombo.SelectedIndex = outputIndex;
        _loadingAudioDevices = false;
    }


    private void AudioSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_webrtc == null) return;
        _webrtc.InputGainPercent = (int)Math.Round(MicVolumeSlider.Value);
        _webrtc.VoiceActivityThreshold = Math.Max(80, 900 - MicSensitivitySlider.Value * 8);
        _webrtc.OutputVolumePercent = (int)Math.Round(OutputVolumeSlider.Value);
    }

    private void InputProfileCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_webrtc == null || InputProfileCombo.SelectedItem is not ComboBoxItem item) return;
        _webrtc.VoiceActivityThreshold = item.Content?.ToString() switch
        {
            "Чёткая речь" => 300,
            "Шумное помещение" => 650,
            _ => 420
        };
    }

    private void ShowScreenFrame(string participantId, byte[] frame)
    {
        try
        {
            if (_screenViewerWindow == null)
            {
                _screenViewerImage = new Image { Stretch = Stretch.Uniform };
                _screenViewerWindow = new Window
                {
                    Title = "Демонстрация экрана",
                    Width = 900, Height = 560, MinWidth = 480, MinHeight = 300,
                    Owner = this, Background = new SolidColorBrush(Color.FromRgb(12, 13, 16)),
                    Content = _screenViewerImage
                };
                _screenViewerWindow.Closed += (_, _) => { _screenViewerWindow = null; _screenViewerImage = null; };
                _screenViewerWindow.Show();
            }
            using var stream = new MemoryStream(frame);
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.StreamSource = stream;
            bitmap.EndInit();
            bitmap.Freeze();
            _screenViewerImage!.Source = bitmap;
            _screenViewerWindow.Title = "Экран: " + (_participantNames.TryGetValue(participantId, out var name) ? name : participantId[..Math.Min(8, participantId.Length)]);
        }
        catch (Exception ex) { StatusText.Text = "Не удалось показать экран: " + ex.Message; }
    }

    private void ScreenShareButton_Click(object sender, RoutedEventArgs e)
    {
        if (_webrtc == null || _relaySocket?.State != WebSocketState.Open)
        {
            StatusText.Text = "Сначала подключись к голосовой комнате.";
            return;
        }
        if (_screenShareTimer != null)
        {
            StopScreenShare();
            return;
        }

        var sources = ScreenCaptureService.GetSources();
        var dialog = new Window
        {
            Title = "Выберите, чем поделиться",
            Width = 720, Height = 560, Owner = this,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = new SolidColorBrush(Color.FromRgb(30, 31, 35)),
            Foreground = Brushes.White, ResizeMode = ResizeMode.NoResize
        };
        var root = new DockPanel { Margin = new Thickness(18) };
        var header = new StackPanel();
        header.Children.Add(new TextBlock { Text = "Выберите, чем поделиться", FontSize = 17, FontWeight = FontWeights.SemiBold });
        header.Children.Add(new TextBlock { Text = "Собеседникам будет доступен выбранный экран или отдельное окно.", Foreground = Brushes.LightGray, Margin = new Thickness(0, 5, 0, 14) });
        DockPanel.SetDock(header, Dock.Top);
        root.Children.Add(header);

        var tabs = new TabControl { Background = new SolidColorBrush(Color.FromRgb(43, 45, 51)), BorderThickness = new Thickness(0) };
        var chromeInfo = new Border { Padding = new Thickness(24), Background = new SolidColorBrush(Color.FromRgb(43, 45, 51)) };
        chromeInfo.Child = new TextBlock
        {
            Text = "Выбор отдельной вкладки Chrome требует браузерного расширения. Пока можно показать окно Chrome целиком во вкладке «Окно».",
            Foreground = Brushes.LightGray, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center
        };
        tabs.Items.Add(new TabItem { Header = "Вкладка Chrome", Content = chromeInfo });

        var windowsList = new ListBox { Background = new SolidColorBrush(Color.FromRgb(43, 45, 51)), Foreground = Brushes.White, BorderThickness = new Thickness(0), Padding = new Thickness(8) };
        foreach (var source in sources.Where(x => x.IsWindow))
            windowsList.Items.Add(CreateScreenShareListItem(source));
        if (windowsList.Items.Count > 0) windowsList.SelectedIndex = 0;
        tabs.Items.Add(new TabItem { Header = "Окно", Content = windowsList });

        var screensList = new ListBox { Background = new SolidColorBrush(Color.FromRgb(43, 45, 51)), Foreground = Brushes.White, BorderThickness = new Thickness(0), Padding = new Thickness(8) };
        foreach (var source in sources.Where(x => !x.IsWindow))
            screensList.Items.Add(CreateScreenShareListItem(source));
        if (screensList.Items.Count > 0) screensList.SelectedIndex = 0;
        tabs.Items.Add(new TabItem { Header = "Весь экран", Content = screensList });
        tabs.SelectedIndex = 2;
        root.Children.Add(tabs);

        var footer = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 14, 0, 0) };
        var audioOption = new CheckBox { Content = "Поделиться системным звуком", IsEnabled = true, IsChecked = false, Foreground = Brushes.LightGray, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 20, 0) };
        var cancel = new Button { Content = "Отмена", Padding = new Thickness(15, 8, 15, 8), Margin = new Thickness(0, 0, 8, 0) };
        var share = new Button { Content = "Поделиться", Padding = new Thickness(18, 8, 18, 8), Background = new SolidColorBrush(Color.FromRgb(0, 104, 170)), Foreground = Brushes.White, BorderThickness = new Thickness(0), IsDefault = true };
        cancel.Click += (_, _) => dialog.Close();
        share.Click += (_, _) =>
        {
            var selected = tabs.SelectedIndex switch
            {
                1 => (windowsList.SelectedItem as ListBoxItem)?.Tag as ScreenShareSource,
                2 => (screensList.SelectedItem as ListBoxItem)?.Tag as ScreenShareSource,
                _ => null
            };
            if (selected == null)
            {
                StatusText.Text = "Выбери окно или экран для демонстрации.";
                return;
            }
            _screenShareSource = selected;
            _systemAudioShareEnabled = audioOption.IsChecked == true;
            StartScreenShare();
            dialog.Close();
        };
        footer.Children.Add(audioOption);
        footer.Children.Add(cancel);
        footer.Children.Add(share);
        DockPanel.SetDock(footer, Dock.Bottom);
        root.Children.Add(footer);
        dialog.Content = root;
        dialog.ShowDialog();
    }

    private ListBoxItem CreateScreenShareListItem(ScreenShareSource source)
    {
        var content = new StackPanel { Width = 190, Margin = new Thickness(5) };
        try
        {
            var previewBytes = ScreenCaptureService.CaptureJpeg(source);
            content.Children.Add(new Image
            {
                Source = CreateAvatarImage(previewBytes),
                Width = 176,
                Height = 96,
                Stretch = Stretch.Uniform,
                Margin = new Thickness(0, 0, 0, 7)
            });
        }
        catch
        {
            content.Children.Add(new Border
            {
                Width = 176,
                Height = 96,
                Background = new SolidColorBrush(Color.FromRgb(22, 24, 29)),
                Child = new TextBlock
                {
                    Text = "Предпросмотр недоступен",
                    Foreground = Brushes.Gray,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                }
            });
        }

        content.Children.Add(new TextBlock
        {
            Text = source.Name,
            Foreground = Brushes.White,
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextAlignment = TextAlignment.Center,
            ToolTip = source.Name
        });
        return new ListBoxItem
        {
            Content = content,
            Tag = source,
            Background = new SolidColorBrush(Color.FromRgb(43, 45, 51)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(65, 68, 77)),
            BorderThickness = new Thickness(1),
            Margin = new Thickness(5),
            Padding = new Thickness(4)
        };
    }

    private void StartScreenShare()
    {
        if (_screenShareSource == null || _webrtc == null) return;
        _screenShareTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(180) };
        _screenShareTimer.Tick += (_, _) =>
        {
            try
            {
                var bytes = ScreenCaptureService.CaptureJpeg(_screenShareSource);
                _webrtc?.SendScreenFrame(bytes);
            }
            catch (Exception ex) { StatusText.Text = "Ошибка захвата экрана: " + ex.Message; StopScreenShare(); }
        };
        _screenShareTimer.Start();
        if (_systemAudioShareEnabled)
        {
            try { _webrtc.StartSystemAudioCapture(); }
            catch (Exception ex)
            {
                _systemAudioShareEnabled = false;
                StatusText.Text = "Экран передаётся, но системный звук не удалось включить: " + ex.Message;
            }
        }
        ScreenShareButton.Content = "■";
        ScreenShareButton.Background = new SolidColorBrush(Color.FromRgb(190, 48, 60));
        StatusText.Text = "Демонстрация экрана запущена. Нажми кнопку ещё раз, чтобы остановить.";
    }

    private void StopScreenShare()
    {
        _screenShareTimer?.Stop();
        _screenShareTimer = null;
        _screenShareSource = null;
        if (_systemAudioShareEnabled)
        {
            _webrtc?.StopSystemAudioCapture();
            _systemAudioShareEnabled = false;
        }
        if (ScreenShareButton != null)
        {
            ScreenShareButton.Content = "▣↗";
            ScreenShareButton.Background = new SolidColorBrush(Color.FromRgb(37, 38, 44));
        }
    }

    private void OpenMicSettingsButton_Click(object sender, RoutedEventArgs e)
    {
        InitializeAudioPopup();
        MicSettingsPopup.IsOpen = !MicSettingsPopup.IsOpen;
    }

    private void AudioDeviceCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingAudioDevices) return;
        try
        {
            if (InputDeviceCombo.SelectedItem is ComboBoxItem input && input.Tag is int inputIndex)
            {
                _selectedInputDeviceIndex = inputIndex;
                Directory.CreateDirectory(Path.GetDirectoryName(InputDeviceFilePath)!);
                File.WriteAllText(InputDeviceFilePath, inputIndex.ToString());
            }
            if (OutputDeviceCombo.SelectedItem is ComboBoxItem output && output.Tag is int outputIndex)
            {
                _selectedOutputDeviceIndex = outputIndex;
                Directory.CreateDirectory(Path.GetDirectoryName(OutputDeviceFilePath)!);
                File.WriteAllText(OutputDeviceFilePath, outputIndex.ToString());
            }
            if (_relaySocket?.State == WebSocketState.Open)
                StatusText.Text = "Устройства сохранены. Новые устройства применятся при следующем звонке.";
        }
        catch (Exception ex)
        {
            StatusText.Text = "Не удалось сохранить аудиоустройство: " + ex.Message;
        }
    }

    private static int LoadOutputDeviceIndex()
    {
        try
        {
            if (File.Exists(OutputDeviceFilePath) &&
                int.TryParse(File.ReadAllText(OutputDeviceFilePath).Trim(), out var index) &&
                index >= -1 && index < WaveOut.DeviceCount)
                return index;
        }
        catch { }
        return -1;
    }

    private void ProfileSettingsButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Window
        {
            Title = "Настройки KIRI Voice", Width = 500, Height = 360,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Owner = this,
            ResizeMode = ResizeMode.NoResize,
            Background = new SolidColorBrush(Color.FromRgb(30, 32, 39)), Foreground = Brushes.White
        };
        var tabs = new TabControl { Margin = new Thickness(14) };

        var profilePanel = new StackPanel { Margin = new Thickness(16) };
        profilePanel.Children.Add(new TextBlock { Text = "Имя пользователя", Foreground = Brushes.LightGray, Margin = new Thickness(0, 0, 0, 8) });
        var nameBox = new TextBox { Text = _profileName, Padding = new Thickness(9),
            Background = new SolidColorBrush(Color.FromRgb(23, 26, 33)), Foreground = Brushes.White };
        profilePanel.Children.Add(nameBox);
        byte[]? pendingAvatarBytes = _myAvatarBytes;
        var avatarButton = new Button { Content = pendingAvatarBytes == null ? "Выбрать аватарку…" : "Изменить аватарку…",
            Padding = new Thickness(10, 7, 10, 7), Margin = new Thickness(0, 14, 0, 0), HorizontalAlignment = HorizontalAlignment.Left };
        var avatarPreview = new Image { Width = 72, Height = 72, Stretch = Stretch.UniformToFill, Margin = new Thickness(0, 12, 0, 0) };
        if (pendingAvatarBytes != null) avatarPreview.Source = CreateAvatarImage(pendingAvatarBytes);
        avatarButton.Click += (_, _) =>
        {
            var picker = new OpenFileDialog { Title = "Выбери аватарку", Filter = "Изображения|*.png;*.jpg;*.jpeg;*.bmp;*.gif" };
            if (picker.ShowDialog(dialog) != true) return;
            try
            {
                pendingAvatarBytes = PrepareAvatarBytes(picker.FileName);
                avatarPreview.Source = CreateAvatarImage(pendingAvatarBytes);
                avatarButton.Content = "Изменить аватарку…";
            }
            catch (Exception ex) { MessageBox.Show(dialog, "Не удалось загрузить изображение: " + ex.Message, "Аватарка"); }
        };
        profilePanel.Children.Add(avatarButton);
        profilePanel.Children.Add(avatarPreview);
        tabs.Items.Add(new TabItem { Header = "Профиль", Content = profilePanel });

        var soundPanel = new StackPanel { Margin = new Thickness(16) };
        soundPanel.Children.Add(new TextBlock { Text = "УСТРОЙСТВО ВВОДА", FontSize = 10, FontWeight = FontWeights.Bold, Foreground = Brushes.Gray, Margin = new Thickness(0, 0, 0, 8) });
        var devices = new ComboBox { Padding = new Thickness(8), MinWidth = 390 };
        devices.Items.Add(new ComboBoxItem { Content = "Устройство по умолчанию Windows", Tag = -1 });
        for (var i = 0; i < WaveIn.DeviceCount; i++)
            devices.Items.Add(new ComboBoxItem { Content = WaveIn.GetCapabilities(i).ProductName, Tag = i });
        var selected = Enumerable.Range(0, devices.Items.Count)
            .FirstOrDefault(i => devices.Items[i] is ComboBoxItem item && item.Tag is int index && index == _selectedInputDeviceIndex);
        devices.SelectedIndex = selected;
        soundPanel.Children.Add(devices);
        soundPanel.Children.Add(new TextBlock { Text = "Выбранное устройство будет использоваться в следующих звонках.", Foreground = Brushes.Gray, FontSize = 10, Margin = new Thickness(0, 6, 0, 0) });

        soundPanel.Children.Add(new TextBlock { Text = "ПРОВЕРКА МИКРОФОНА", FontSize = 10, FontWeight = FontWeights.Bold, Foreground = Brushes.Gray, Margin = new Thickness(0, 22, 0, 8) });
        var level = new ProgressBar { Height = 14, Minimum = 0, Maximum = 100, Value = 0 };
        soundPanel.Children.Add(level);
        var testStatus = new TextBlock { Text = "Нажми «Начать проверку» и произнеси несколько слов.", Foreground = Brushes.LightGray, FontSize = 11, Margin = new Thickness(0, 8, 0, 10) };
        soundPanel.Children.Add(testStatus);
        var testButton = new Button { Content = "Начать проверку", Padding = new Thickness(12, 7, 12, 7), HorizontalAlignment = HorizontalAlignment.Left };
        WaveIn? testInput = null;
        testButton.Click += (_, _) =>
        {
            if (testInput == null && (_webrtc != null || _localVoiceChat != null))
            {
                testStatus.Text = "Для проверки микрофона сначала отключись от текущего звонка.";
                return;
            }
            if (testInput != null)
            {
                try { testInput.StopRecording(); } catch { }
                testInput.Dispose();
                testInput = null;
                testButton.Content = "Начать проверку";
                testStatus.Text = "Проверка остановлена.";
                level.Value = 0;
                return;
            }
            if (devices.SelectedItem is not ComboBoxItem selectedItem || selectedItem.Tag is not int deviceIndex)
            {
                testStatus.Text = "Выбери доступный микрофон.";
                return;
            }
            try
            {
                testInput = new WaveIn { DeviceNumber = deviceIndex, WaveFormat = new WaveFormat(16000, 16, 1), BufferMilliseconds = 50, NumberOfBuffers = 3 };
                testInput.DataAvailable += (_, args) =>
                {
                    if (args.BytesRecorded < 2) return;
                    double sum = 0;
                    var count = args.BytesRecorded / 2;
                    for (var i = 0; i < count; i++)
                    {
                        var sample = BitConverter.ToInt16(args.Buffer, i * 2);
                        sum += (double)sample * sample;
                    }
                    var rms = Math.Sqrt(sum / count);
                    var value = Math.Clamp(rms / 5000.0 * 100.0, 0, 100);
                    Dispatcher.Invoke(() => level.Value = value);
                };
                testInput.RecordingStopped += (_, args) =>
                {
                    if (args.Exception != null)
                        Dispatcher.Invoke(() => testStatus.Text = "Ошибка микрофона: " + args.Exception.Message);
                };
                testInput.StartRecording();
                testButton.Content = "Остановить проверку";
                testStatus.Text = "Говори в микрофон — индикатор должен двигаться.";
            }
            catch (Exception ex)
            {
                testInput?.Dispose();
                testInput = null;
                testStatus.Text = "Не удалось запустить микрофон: " + ex.Message;
            }
        };
        soundPanel.Children.Add(testButton);
        tabs.Items.Add(new TabItem { Header = "Микрофон", Content = soundPanel });
        var storage = new StackPanel { Margin = new Thickness(16) };
        var usage = new TextBlock { Foreground = Brushes.LightGray, TextWrapping = TextWrapping.Wrap };
        storage.Children.Add(usage);
        void RefreshStorage()
        {
            try
            {
                FileTransferStorage.EnsureDirectories();
                usage.Text = string.Join("\n", new[] { "Images", "Files", "Temp" }.Select(folder =>
                    folder + ": " + (Directory.EnumerateFiles(Path.Combine(FileTransferStorage.Root, folder), "*", SearchOption.AllDirectories)
                    .Sum(file => new FileInfo(file).Length) / 1048576.0).ToString("F2") + " МиБ"));
            }
            catch (Exception ex) { usage.Text = ex.Message; }
        }
        RefreshStorage();
        var openStorage = new Button { Content = "Показать локальные файлы", Margin = new Thickness(0, 12, 0, 0) };
        openStorage.Click += (_, _) => { try { FileTransferStorage.EnsureDirectories(); Process.Start(new ProcessStartInfo(FileTransferStorage.Root) { UseShellExecute = true }); } catch (Exception ex) { usage.Text = ex.Message; } };
        storage.Children.Add(openStorage);
        var seed = new CheckBox { Content = "Раздавать скачанные файлы", IsChecked = _allowFileSeeding, Foreground = Brushes.White, Margin = new Thickness(0, 12, 0, 0) };
        seed.Checked += (_, _) => _allowFileSeeding = true;
        seed.Unchecked += (_, _) => _allowFileSeeding = false;
        storage.Children.Add(seed);
        storage.Children.Add(new TextBlock { Text = "Лимит отдачи (КиБ/с)", Foreground = Brushes.LightGray, Margin = new Thickness(0, 8, 0, 0) });
        var limit = new Slider { Minimum = 64, Maximum = 16384, Value = _uploadLimitKiB, TickFrequency = 64, IsSnapToTickEnabled = true };
        var limitLabel = new TextBlock { Text = _uploadLimitKiB + " КиБ/с", Foreground = Brushes.White };
        limit.ValueChanged += (_, _) => { _uploadLimitKiB = (int)limit.Value; limitLabel.Text = _uploadLimitKiB + " КиБ/с"; };
        storage.Children.Add(limit);
        storage.Children.Add(limitLabel);
        tabs.Items.Add(new TabItem { Header = "Хранилище", Content = storage });

        var root = new DockPanel();
        DockPanel.SetDock(tabs, Dock.Top);
        root.Children.Add(tabs);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(14, 0, 14, 14) };
        var save = new Button { Content = "Сохранить", Padding = new Thickness(14, 7, 14, 7), IsDefault = true };
        var cancel = new Button { Content = "Отмена", Padding = new Thickness(14, 7, 14, 7), Margin = new Thickness(8, 0, 0, 0), IsCancel = true };
        save.Click += (_, _) =>
        {
            var value = nameBox.Text.Trim();
            if (string.IsNullOrWhiteSpace(value) || value.Length > 32)
            {
                MessageBox.Show(dialog, "Имя должно содержать от 1 до 32 символов.", "Профиль", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            try
            {
                SaveProfileName(value);
                if (pendingAvatarBytes != null)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(AvatarFilePath)!);
                    File.WriteAllBytes(AvatarFilePath, pendingAvatarBytes);
                }
                else if (File.Exists(AvatarFilePath))
                    File.Delete(AvatarFilePath);
                if (devices.SelectedItem is ComboBoxItem item && item.Tag is int index)
                {
                    _selectedInputDeviceIndex = index;
                    Directory.CreateDirectory(Path.GetDirectoryName(InputDeviceFilePath)!);
                    File.WriteAllText(InputDeviceFilePath, index.ToString());
                }
            }
            catch (Exception ex) { MessageBox.Show(dialog, ex.Message, "Настройки"); return; }
            _profileName = value;
            _myAvatarBytes = pendingAvatarBytes;
            ProfileAvatarImage.Source = _myAvatarBytes == null ? null : CreateAvatarImage(_myAvatarBytes);
            _participantAvatarBytes[_friendCode] = _myAvatarBytes ?? Array.Empty<byte>();
            if (_relaySocket?.State == WebSocketState.Open)
                _ = SendRoomTextAsync("AVATAR|" + _friendCode + "|" +
                    (_myAvatarBytes is { Length: > 0 } ? Convert.ToBase64String(_myAvatarBytes) : ""));
            _profileName = value;
            ProfileNameText.Text = value;
            UserNameBox.Text = value;
            _participantNames[_friendCode] = value;
            RefreshParticipants();
            dialog.DialogResult = true;
            dialog.Close();
        };
        cancel.Click += (_, _) => dialog.Close();
        buttons.Children.Add(save);
        buttons.Children.Add(cancel);
        DockPanel.SetDock(buttons, Dock.Bottom);
        root.Children.Add(buttons);
        dialog.Content = root;
        dialog.Closed += (_, _) =>
        {
            if (testInput != null)
            {
                try { testInput.StopRecording(); } catch { }
                testInput.Dispose();
                testInput = null;
            }
        };
        dialog.ShowDialog();
    }

    private static byte[]? LoadAvatarBytes()
    {
        try { return File.Exists(AvatarFilePath) ? File.ReadAllBytes(AvatarFilePath) : null; }
        catch { return null; }
    }

    private static BitmapImage CreateAvatarImage(byte[] bytes)
    {
        using var stream = new MemoryStream(bytes);
        var image = new BitmapImage();
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.StreamSource = stream;
        image.EndInit();
        image.Freeze();
        return image;
    }

    private static byte[] PrepareAvatarBytes(string path)
    {
        var source = new BitmapImage();
        source.BeginInit();
        source.CacheOption = BitmapCacheOption.OnLoad;
        source.UriSource = new Uri(path, UriKind.Absolute);
        source.EndInit();
        var side = Math.Min(source.PixelWidth, source.PixelHeight);
        var crop = new CroppedBitmap(source, new Int32Rect(
            (source.PixelWidth - side) / 2, (source.PixelHeight - side) / 2, side, side));
        var resized = new TransformedBitmap(crop, new ScaleTransform(256.0 / side, 256.0 / side));
        resized.Freeze();
        for (var quality = 82; quality >= 42; quality -= 10)
        {
            var encoder = new JpegBitmapEncoder { QualityLevel = quality };
            encoder.Frames.Add(BitmapFrame.Create(resized));
            using var output = new MemoryStream();
            encoder.Save(output);
            if (output.Length <= 45 * 1024) return output.ToArray();
        }
        throw new InvalidOperationException("Изображение слишком большое после сжатия. Выбери другое.");
    }

    private void ShowParticipantVolumeDialog(string participantId)
    {
        if (_webrtc == null) return;
        var name = _participantNames.TryGetValue(participantId, out var knownName) ? knownName : participantId[..Math.Min(8, participantId.Length)];
        var dialog = new Window
        {
            Title = "Громкость участника", Width = 390, Height = 205,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Owner = this,
            ResizeMode = ResizeMode.NoResize, Background = new SolidColorBrush(Color.FromRgb(30, 32, 39)),
            Foreground = Brushes.White
        };
        var panel = new StackPanel { Margin = new Thickness(20) };
        panel.Children.Add(new TextBlock { Text = name, FontSize = 16, FontWeight = FontWeights.SemiBold });
        var valueText = new TextBlock { Text = _webrtc.GetRemoteVolume(participantId) + "%", Foreground = Brushes.LightGray, Margin = new Thickness(0, 12, 0, 4) };
        var slider = new Slider { Minimum = 0, Maximum = 300, TickFrequency = 25, IsSnapToTickEnabled = false,
            Value = _webrtc.GetRemoteVolume(participantId), Width = 330 };
        slider.ValueChanged += (_, _) =>
        {
            var value = (int)Math.Round(slider.Value);
            _webrtc?.SetRemoteVolume(participantId, value);
            valueText.Text = value + "%";
        };
        panel.Children.Add(valueText);
        panel.Children.Add(slider);
        panel.Children.Add(new TextBlock { Text = "100% — обычная громкость · 300% — усиление", FontSize = 10, Foreground = Brushes.Gray, Margin = new Thickness(0, 8, 0, 0) });
        dialog.Content = panel;
        dialog.ShowDialog();
    }

    private static int LoadInputDeviceIndex()
    {
        try
        {
            if (File.Exists(InputDeviceFilePath) &&
                int.TryParse(File.ReadAllText(InputDeviceFilePath).Trim(), out var index) &&
                index >= 0 && index < WaveIn.DeviceCount)
                return index;
        }
        catch { }
        return -1;
    }

    private void SetParticipantSpeaking(string participantId, bool speaking)
    {
        if (speaking) _speakingParticipants.Add(participantId);
        else _speakingParticipants.Remove(participantId);

        if (_participantAvatarBorders.TryGetValue(participantId, out var avatar))
        {
            avatar.BorderBrush = speaking ? Brushes.LimeGreen : new SolidColorBrush(Color.FromRgb(67, 72, 86));
            avatar.BorderThickness = speaking ? new Thickness(3) : new Thickness(1);
        }
    }

    private void RefreshParticipants()
    {
        ParticipantsSidePanel.Children.Clear();
        ParticipantsCenterPanel.Children.Clear();
        _participantAvatarBorders.Clear();
        foreach (var participant in _roomParticipants.OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
        {
            var displayName = _participantNames.TryGetValue(participant, out var savedName)
                ? savedName : FindFriendName(participant) ?? participant[..Math.Min(8, participant.Length)];
            var speaking = _speakingParticipants.Contains(participant);
            ParticipantsSidePanel.Children.Add(new TextBlock { Text = (speaking ? "●  " : "○  ") + displayName,
                Foreground = speaking ? Brushes.LimeGreen : participant == _friendCode ? Brushes.LightGreen : Brushes.WhiteSmoke,
                FontSize = 11, Margin = new Thickness(0, 2, 0, 2) });
            var card = new Border { Background = new SolidColorBrush(Color.FromRgb(43, 48, 62)),
                CornerRadius = new CornerRadius(12), Padding = new Thickness(16), Margin = new Thickness(8), Width = 140 };
            var stack = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center };
            UIElement avatarContent;
            if (_participantAvatarBytes.TryGetValue(participant, out var avatarData) && avatarData.Length > 0)
                avatarContent = new Image { Source = CreateAvatarImage(avatarData), Stretch = Stretch.UniformToFill };
            else
                avatarContent = new TextBlock { Text = string.IsNullOrWhiteSpace(displayName) ? "?" : displayName.Substring(0, 1).ToUpperInvariant(),
                    FontSize = 25, FontWeight = FontWeights.Bold, Foreground = Brushes.White,
                    HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            var avatarBorder = new Border
            {
                Width = 64, Height = 64, CornerRadius = new CornerRadius(32), Padding = new Thickness(2),
                BorderThickness = speaking ? new Thickness(3) : new Thickness(1),
                BorderBrush = speaking ? Brushes.LimeGreen : new SolidColorBrush(Color.FromRgb(67, 72, 86)),
                Background = new SolidColorBrush(Color.FromRgb(73, 82, 130)),
                Child = new Border { CornerRadius = new CornerRadius(29), ClipToBounds = true,
                    Background = new SolidColorBrush(Color.FromRgb(73, 82, 130)), Child = avatarContent },
                Cursor = participant == _friendCode ? System.Windows.Input.Cursors.Arrow : System.Windows.Input.Cursors.Hand,
                ToolTip = participant == _friendCode ? null : "Нажми, чтобы настроить громкость"
            };
            if (participant != _friendCode)
                avatarBorder.MouseLeftButtonUp += (_, args) => { args.Handled = true; ShowParticipantVolumeDialog(participant); };
            _participantAvatarBorders[participant] = avatarBorder;
            stack.Children.Add(avatarBorder);
            stack.Children.Add(new TextBlock { Text = displayName, Foreground = Brushes.White, FontSize = 12,
                Margin = new Thickness(0, 8, 0, 0), HorizontalAlignment = HorizontalAlignment.Center });
            stack.Children.Add(new TextBlock { Text = participant == _friendCode ? (speaking ? "Вы говорите" : "Вы") : (speaking ? "Говорит" : "В комнате"),
                Foreground = speaking ? Brushes.LimeGreen : Brushes.LightGreen, FontSize = 10, HorizontalAlignment = HorizontalAlignment.Center });
            if (participant != _friendCode)
            {
                var addButton = new Button
                {
                    Content = _friends.Any(friend => friend.Id == participant) ? "Уже друг" : "Добавить в друзья",
                    Tag = participant, Padding = new Thickness(7, 4, 7, 4), Margin = new Thickness(0, 8, 0, 0),
                    IsEnabled = !_friends.Any(friend => friend.Id == participant)
                };
                addButton.Click += AddParticipantFriendButton_Click;
                stack.Children.Add(addButton);
            }
            card.Child = stack;
            ParticipantsCenterPanel.Children.Add(card);
        }
    }

    private readonly Dictionary<string, string> _offeredFilePaths = new(StringComparer.OrdinalIgnoreCase);

    private void ChatFiles_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = (e.Data.GetDataPresent(DataFormats.FileDrop) || e.Data.GetDataPresent(DataFormats.Bitmap) || e.Data.GetDataPresent(DataFormats.UnicodeText) || e.Data.GetDataPresent(DataFormats.Text) || e.Data.GetDataPresent("UniformResourceLocatorW"))
            ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private async void ChatFiles_Drop(object sender, DragEventArgs e)
    {
        e.Handled = true;
        if (e.Data.GetData(DataFormats.FileDrop) is string[] paths)
            QueueChatFiles(paths);
        else await OfferImageDataAsync(e.Data);
    }

    private async void ChatFiles_Paste(object sender, DataObjectPastingEventArgs e)
    {
        if (e.DataObject.GetDataPresent(DataFormats.Bitmap) || e.DataObject.GetDataPresent(DataFormats.FileDrop))
        {
            e.CancelCommand();
            if (e.DataObject.GetData(DataFormats.FileDrop) is string[] files) QueueChatFiles(files);
            else await OfferImageDataAsync(e.DataObject);
        }
    }

    private async Task OfferImageDataAsync(IDataObject data)
    {
        try
        {
            FileTransferStorage.EnsureDirectories();
            var path = Path.Combine(FileTransferStorage.Root, "Images", Guid.NewGuid().ToString("N") + ".png");
            if (data.GetData(DataFormats.Bitmap) is BitmapSource image)
            {
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(image));
                using (var stream = File.Create(path)) encoder.Save(stream);
            }
            else if ((data.GetData(DataFormats.UnicodeText) as string ?? data.GetData(DataFormats.Text) as string) is string text &&
                Uri.TryCreate(text.Trim(), UriKind.Absolute, out var uri) && (uri.Scheme == "https" || uri.Scheme == "http"))
            {
                using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
                using var response = await http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead);
                response.EnsureSuccessStatusCode();
                var type = response.Content.Headers.ContentType?.MediaType;
                var extension = type switch { "image/png" => ".png", "image/jpeg" => ".jpg", "image/gif" => ".gif", "image/webp" => ".webp", "image/bmp" => ".bmp", _ => null };
                if (extension == null) throw new IOException("Ссылка не ведёт на поддерживаемую картинку.");
                path = Path.ChangeExtension(path, extension);
                await using (var output = File.Create(path)) await response.Content.CopyToAsync(output);
            }
            else return;
            QueueChatFiles(new[] { path });
        }
        catch (Exception ex) { StatusText.Text = "Не удалось прикрепить изображение: " + ex.Message; }
    }

    private async void ChatFiles_Pick(object sender, RoutedEventArgs e)
    {
        var picker = new OpenFileDialog { Multiselect = true, Title = "Прикрепить файлы" };
        if (picker.ShowDialog(this) == true) QueueChatFiles(picker.FileNames);
    }

    private readonly List<string> _pendingChatFiles = new();
    private void QueueChatFiles(IEnumerable<string> paths)
    {
        foreach (var path in paths)
            if (File.Exists(path) && !_pendingChatFiles.Contains(path)) _pendingChatFiles.Add(path);
        RefreshPendingAttachments();
    }

    private void RefreshPendingAttachments()
    {
        PendingAttachmentsPanel.Children.Clear();
        foreach (var path in _pendingChatFiles.ToArray())
        {
            var tile = new StackPanel { Width = 135, Margin = new Thickness(4) };
            try
            {
                var image = new BitmapImage();
                image.BeginInit();
                image.CacheOption = BitmapCacheOption.OnLoad;
                image.DecodePixelWidth = 120;
                image.UriSource = new Uri(path, UriKind.Absolute);
                image.EndInit();
                tile.Children.Add(new Image { Source = image, Height = 65, Stretch = Stretch.Uniform });
            }
            catch { }
            tile.Children.Add(new TextBlock { Text = Path.GetFileName(path), Foreground = Brushes.WhiteSmoke, TextTrimming = TextTrimming.CharacterEllipsis });
            var remove = new Button { Content = "× Удалить" };
            remove.Click += (_, _) => { _pendingChatFiles.Remove(path); RefreshPendingAttachments(); };
            tile.Children.Add(remove);
            PendingAttachmentsPanel.Children.Add(tile);
        }
    }

    private async Task OfferChatFilesAsync(string[] paths)
    {
        var connection = _webrtc;
        if (connection == null || connection.FilePeers.Length == 0)
        {
            StatusText.Text = "Нет участников с прямым соединением.";
            return;
        }
        foreach (var path in paths)
        {
            if (!File.Exists(path)) continue;
            try
            {
                StatusText.Text = "Подготовка файла: " + Path.GetFileName(path);
                var manifest = await FileTransferManifest.CreateAsync(path, CancellationToken.None);
                if (_webrtc != connection) return;
                _offeredFilePaths[manifest.Sha256] = path;
                _fileManifests[manifest.Sha256] = manifest;
                var packet = Encoding.UTF8.GetBytes("OFFER|" + JsonSerializer.Serialize(manifest));
                var count = 0;
                foreach (var peer in connection.FilePeers)
                    if (connection.SendFilePacket(peer, packet)) count++;
                if (count > 0)
                    AddChatMessage(_profileName, "📎 " + manifest.Name + " · " + manifest.Length.ToString("N0") + " байт");
                StatusText.Text = count > 0 ? "Файл предложен участникам напрямую." : "Нет доступных получателей.";
            }
            catch (Exception ex) { StatusText.Text = "Ошибка подготовки файла: " + ex.Message; }
        }
    }

    private readonly Dictionary<string, FileTransferManifest> _fileManifests = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, HashSet<string>> _fileSources = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, TaskCompletionSource<byte[]>> _chunkRequests = new();
    private readonly HashSet<string> _activeDownloads = new(StringComparer.OrdinalIgnoreCase);
    private bool _allowFileSeeding = true;
    private int _uploadLimitKiB = 2048;
    private readonly SemaphoreSlim _uploadGate = new(1, 1);
    private long _nextUploadTick;

    private bool TryFileSend(string peer, byte[] packet)
    {
        try { return _webrtc?.SendFilePacket(peer, packet) == true; }
        catch { return false; }
    }

    private void AdvertiseFile(FileTransferManifest manifest)
    {
        var packet = Encoding.UTF8.GetBytes("OFFER|" + JsonSerializer.Serialize(manifest));
        foreach (var peer in _webrtc?.FilePeers ?? Array.Empty<string>()) TryFileSend(peer, packet);
    }

    private async void ReceiveFileOffer(string participantId, byte[] packet)
    {
        try
        {
            if (packet.Length > 0 && packet[0] == 1)
            {
                if (packet.Length < 49) return;
                var id = new Guid(packet.AsSpan(1, 16)).ToString("N");
                if (!_chunkRequests.TryGetValue(participantId + ":" + id, out var request)) return;
                var data = packet.AsSpan(49).ToArray();
                if (CryptographicOperations.FixedTimeEquals(SHA256.HashData(data), packet.AsSpan(17, 32)))
                    request.TrySetResult(data);
                return;
            }
            if (packet.Length > 8192) return;
            var text = Encoding.UTF8.GetString(packet);
            if (text.StartsWith("GET|", StringComparison.Ordinal))
            {
                var fields = text.Split('|');
                if (fields.Length != 4 || !_allowFileSeeding || !Guid.TryParseExact(fields[3], "N", out var requestId) ||
                    !_offeredFilePaths.TryGetValue(fields[1], out var path) ||
                    !_fileManifests.TryGetValue(fields[1], out var local) ||
                    !long.TryParse(fields[2], out var index) || index < 0 || index >= local.ChunkCount) return;
                var size = local.GetChunkLength(index);
                var reply = new byte[49 + size];
                reply[0] = 1;
                requestId.TryWriteBytes(reply.AsSpan(1, 16));
                await using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 32768, true);
                if (input.Length != local.Length) return;
                input.Position = index * local.ChunkSize;
                await input.ReadExactlyAsync(reply.AsMemory(49, size));
                SHA256.HashData(reply.AsSpan(49)).CopyTo(reply.AsSpan(17, 32));
                await _uploadGate.WaitAsync();
                try
                {
                    var delay = _nextUploadTick - Environment.TickCount64;
                    if (delay > 0) await Task.Delay((int)Math.Min(delay, 60000));
                    if (!_allowFileSeeding) return;
                    TryFileSend(participantId, reply);
                    _nextUploadTick = Environment.TickCount64 + Math.Max(1L, (long)Math.Ceiling(reply.Length * 1000.0 / (_uploadLimitKiB * 1024.0)));
                }
                finally { _uploadGate.Release(); }
                return;
            }
            if (!text.StartsWith("OFFER|", StringComparison.Ordinal)) return;
            var manifest = JsonSerializer.Deserialize<FileTransferManifest>(text.Substring(6));
            if (manifest == null || !manifest.IsValid) return;
            if (!_fileSources.TryGetValue(manifest.Sha256, out var sources))
            {
                sources = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                _fileSources[manifest.Sha256] = sources;
                var name = _participantNames.TryGetValue(participantId, out var display) ? display : participantId;
                AddFileDownloadCard(name, manifest);
            }
            sources.Add(participantId);
        }
        catch (Exception ex) { StatusText.Text = "Ошибка передачи файла: " + ex.Message; }
    }

    private void AddFileDownloadCard(string sender, FileTransferManifest manifest)
    {
        var panel = new StackPanel { Margin = new Thickness(8) };
        panel.Children.Add(new TextBlock { Text = sender + " · " + manifest.Name, Foreground = Brushes.WhiteSmoke, TextWrapping = TextWrapping.Wrap });
        var status = new TextBlock { Text = manifest.Length.ToString("N0") + " байт", Foreground = Brushes.LightGray };
        panel.Children.Add(status);
        var progress = new ProgressBar { Height = 6, Minimum = 0, Maximum = 100, Margin = new Thickness(0, 5, 0, 5) };
        panel.Children.Add(progress);
        var download = new Button { Content = "Скачать", HorizontalAlignment = HorizontalAlignment.Left, Padding = new Thickness(10, 4, 10, 4) };
        var cancel = new Button { Content = "Отмена", HorizontalAlignment = HorizontalAlignment.Left, Visibility = Visibility.Collapsed };
        panel.Children.Add(download);
        panel.Children.Add(cancel);
        CancellationTokenSource? cts = null;
        cancel.Click += (_, _) => cts?.Cancel();
        download.Click += async (_, _) =>
        {
            if (!_activeDownloads.Add(manifest.Sha256)) return;
            cts = new CancellationTokenSource();
            download.IsEnabled = false;
            cancel.Visibility = Visibility.Visible;
            try
            {
                var path = await DownloadOfferedFileAsync(manifest, progress, status, cts.Token);
                download.Content = "Скачано";
                status.Text = "Сохранено: " + path;
                if (_allowFileSeeding) AdvertiseFile(manifest);
            }
            catch (Exception ex) { status.Text = ex is OperationCanceledException ? "Отменено" : ex.Message; download.IsEnabled = true; }
            finally { cancel.Visibility = Visibility.Collapsed; cts.Dispose(); cts = null; _activeDownloads.Remove(manifest.Sha256); }
        };
        ChatMessagesPanel.Children.Add(panel);
        ChatScrollViewer.ScrollToEnd();
    }

    private async Task<byte[]> RequestFileChunkAsync(string peer, FileTransferManifest manifest, long index, CancellationToken token)
    {
        var id = Guid.NewGuid().ToString("N");
        var key = peer + ":" + id;
        var response = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        _chunkRequests[key] = response;
        try
        {
            if (!TryFileSend(peer, Encoding.UTF8.GetBytes($"GET|{manifest.Sha256}|{index}|{id}")))
                throw new IOException("Источник отключён.");
            var bytes = await response.Task.WaitAsync(TimeSpan.FromSeconds(8), token);
            if (bytes.Length != manifest.GetChunkLength(index)) throw new IOException("Неверный размер части.");
            return bytes;
        }
        finally { _chunkRequests.Remove(key); }
    }

    private async Task<string> DownloadOfferedFileAsync(FileTransferManifest manifest, ProgressBar progress, TextBlock status, CancellationToken token)
    {
        if (!FileTransferStorage.HasSpace(manifest.Length)) throw new IOException("Недостаточно места на диске.");
        var temp = Path.Combine(FileTransferStorage.Temp, Guid.NewGuid().ToString("N") + ".part");
        var watch = Stopwatch.StartNew();
        long written = 0;
        try
        {
            await using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true))
            {
                for (long index = 0; index < manifest.ChunkCount;)
                {
                    token.ThrowIfCancellationRequested();
                    var peers = _webrtc?.FilePeers.Where(p => _fileSources.TryGetValue(manifest.Sha256, out var sources) && sources.Contains(p)).ToArray() ?? Array.Empty<string>();
                    if (peers.Length == 0) throw new IOException("Нет доступных источников файла.");
                    var count = (int)Math.Min(Math.Min(peers.Length, 8), manifest.ChunkCount - index);
                    var start = index;
                    var tasks = Enumerable.Range(0, count).Select(async offset =>
                    {
                        for (var attempt = 0; attempt < peers.Length; attempt++)
                        {
                            try { return await RequestFileChunkAsync(peers[(offset + attempt) % peers.Length], manifest, start + offset, token); }
                            catch (Exception ex) when (ex is IOException || ex is TimeoutException) { }
                        }
                        throw new IOException("Все источники части недоступны.");
                    }).ToArray();
                    var chunks = await Task.WhenAll(tasks);
                    foreach (var chunk in chunks) { await output.WriteAsync(chunk.AsMemory(), token); written += chunk.Length; }
                    index += count;
                    var speed = written / Math.Max(0.1, watch.Elapsed.TotalSeconds);
                    progress.Value = manifest.Length == 0 ? 100 : 100.0 * written / manifest.Length;
                    status.Text = $"{progress.Value:F1}% · {speed / 1048576:F2} МиБ/с · осталось {(manifest.Length - written) / Math.Max(1, speed):F0} с";
                }
            }
            if (!await FileTransferStorage.VerifyAsync(temp, manifest, token)) throw new IOException("SHA-256 файла не совпадает.");
            var ext = Path.GetExtension(manifest.Name).ToLowerInvariant();
            var folder = Path.Combine(FileTransferStorage.Root, new[] { ".png", ".jpg", ".jpeg", ".gif", ".webp", ".bmp" }.Contains(ext) ? "Images" : "Files");
            var destination = Path.Combine(folder, Guid.NewGuid().ToString("N") + "_" + manifest.Name);
            File.Move(temp, destination);
            _offeredFilePaths[manifest.Sha256] = destination;
            _fileManifests[manifest.Sha256] = manifest;
            progress.Value = 100;
            return destination;
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    private async void SendChatButton_Click(object sender, RoutedEventArgs e)
    {
        if (_pendingChatFiles.Count > 0)
        {
            if (_webrtc?.FilePeers.Length > 0)
            {
                var files = _pendingChatFiles.ToArray();
                _pendingChatFiles.Clear();
                RefreshPendingAttachments();
                await OfferChatFilesAsync(files);
            }
            else { StatusText.Text = "Нет прямого соединения для отправки вложений."; return; }
        }
        var message = ChatInputBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(message)) return;
        if (_relaySocket?.State != WebSocketState.Open) { StatusText.Text = "Сначала подключись к голосовой комнате."; return; }
        if (message.Length > 4000) { StatusText.Text = "Сообщение слишком длинное (максимум 4000 символов)."; return; }
        var payload = Encoding.UTF8.GetBytes("CHAT|" + message);
        await _relaySendLock.WaitAsync();
        try
        {
            if (_relaySocket?.State == WebSocketState.Open)
                await _relaySocket.SendAsync(payload, WebSocketMessageType.Text, true, CancellationToken.None);
            AddChatMessage(_profileName, message);
            ChatInputBox.Clear();
        }
        catch (Exception ex) { StatusText.Text = "Не удалось отправить сообщение: " + ex.Message; }
        finally { _relaySendLock.Release(); }
    }

    private string? _chatHistoryPath;
    private bool _restoringHistory;
    private sealed record SavedChatMessage(string Sender, string Message);
    private void LoadRoomHistory(string roomId)
    {
        ChatMessagesPanel.Children.Clear();
        _fileSources.Clear();
        _chatHistoryPath = null;
        try
        {
            var folder = Path.Combine(FileTransferStorage.Root, "History");
            Directory.CreateDirectory(folder);
            _chatHistoryPath = Path.Combine(folder, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(roomId))) + ".jsonl");
            if (!File.Exists(_chatHistoryPath)) return;
            _restoringHistory = true;
            foreach (var line in File.ReadLines(_chatHistoryPath))
            {
                try { var item = JsonSerializer.Deserialize<SavedChatMessage>(line); if (item != null) AddChatMessage(item.Sender, item.Message); }
                catch (JsonException) { }
            }
        }
        catch (Exception ex) { StatusText.Text = "Ошибка истории: " + ex.Message; }
        finally { _restoringHistory = false; }
    }

    private void AddChatMessage(string sender, string message)
    {
        if (!_restoringHistory && _chatHistoryPath != null)
        {
            try { File.AppendAllText(_chatHistoryPath, JsonSerializer.Serialize(new SavedChatMessage(sender, message)) + Environment.NewLine); }
            catch (Exception ex) { StatusText.Text = "Ошибка сохранения истории: " + ex.Message; }
        }
        var block = new Border { Background = new SolidColorBrush(Color.FromRgb(43, 47, 57)),
            CornerRadius = new CornerRadius(7), Padding = new Thickness(8, 5, 8, 5), Margin = new Thickness(0, 0, 0, 5) };
        var stack = new StackPanel();
        stack.Children.Add(new TextBlock { Text = sender, Foreground = new SolidColorBrush(Color.FromRgb(170, 179, 255)), FontSize = 10, FontWeight = FontWeights.SemiBold });
        stack.Children.Add(new TextBlock { Text = message, Foreground = Brushes.WhiteSmoke, FontSize = 12, TextWrapping = TextWrapping.Wrap });
        block.Child = stack;
        ChatMessagesPanel.Children.Add(block);
        ChatScrollViewer.ScrollToEnd();
    }

    protected override void OnClosed(EventArgs e)
    {
        DisconnectButton_Click(this, new RoutedEventArgs());
        try { _presenceSocket?.Abort(); } catch { }
        _presenceSocket?.Dispose();
        _presenceSocket = null;
        base.OnClosed(e);
    }
}