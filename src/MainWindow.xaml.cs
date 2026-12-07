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
using System.Runtime.InteropServices;
using System.Windows.Interop;
using System.Windows.Input;

namespace KiriVoice;

public partial class MainWindow : Window
{
    private const int Port = 5050;
    private const int WmHotkey = 0x0312;
    private const int HotkeyMicrophoneId = 5101;
    private const int HotkeyDeafenId = 5102;
    private const int HotkeyScreenShareId = 5103;
    private const uint HotkeyModAlt = 0x0001;
    private const uint HotkeyModControl = 0x0002;
    private const uint HotkeyModShift = 0x0004;
    private const uint HotkeyModWindows = 0x0008;
    private const uint HotkeyModNoRepeat = 0x4000;

    private sealed class HotkeyGesture
    {
        public uint Modifiers { get; set; }
        public uint VirtualKey { get; set; }

        public HotkeyGesture() { }

        public HotkeyGesture(uint modifiers, uint virtualKey)
        {
            Modifiers = modifiers;
            VirtualKey = virtualKey;
        }

        public HotkeyGesture Clone() => new(Modifiers, VirtualKey);
    }

    private sealed class HotkeySettings
    {
        public HotkeyGesture Microphone { get; set; } = new(HotkeyModControl | HotkeyModShift, 0x51);
        public HotkeyGesture Deafen { get; set; } = new(HotkeyModControl | HotkeyModShift, 0x57);
        public HotkeyGesture ScreenShare { get; set; } = new(HotkeyModControl | HotkeyModShift, 0x53);

        public HotkeySettings() { }

        public HotkeySettings Clone() => new()
        {
            Microphone = Microphone.Clone(),
            Deafen = Deafen.Clone(),
            ScreenShare = ScreenShare.Clone()
        };
    }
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
    private string? _dismissedUpdateVersion;
    private readonly List<FriendContact> _friends = new();
    private readonly Dictionary<string, string> _participantNames = new(StringComparer.OrdinalIgnoreCase);
    private VoiceChatService? _voiceChat;
    private LocalLanVoiceService? _localVoiceChat;
    private WebRtcPeerService? _webrtc;
    private readonly SemaphoreSlim _relaySendLock = new(1, 1);
    private bool _microphoneEnabled;
    private bool _isDeafened;
    private HotkeySettings _hotkeySettings = new();
    private HwndSource? _hotkeySource;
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
    private static string HotkeySettingsFilePath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "KIRI Voice", "hotkeys.json");

    public MainWindow()
    {
        InitializeComponent();
        _hotkeySettings = LoadHotkeySettings();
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


    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var handle = new WindowInteropHelper(this).Handle;
        _hotkeySource = HwndSource.FromHwnd(handle);
        _hotkeySource?.AddHook(HotkeyWindowProc);
        ApplyGlobalHotkeys();
    }

    private IntPtr HotkeyWindowProc(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message != WmHotkey) return IntPtr.Zero;

        var hotkeyId = wParam.ToInt32();
        handled = true;
        Dispatcher.BeginInvoke(new Action(() =>
        {
            switch (hotkeyId)
            {
                case HotkeyMicrophoneId:
                    MicrophoneButton_Click(this, new RoutedEventArgs());
                    break;
                case HotkeyDeafenId:
                    DeafenButton_Click(this, new RoutedEventArgs());
                    break;
                case HotkeyScreenShareId:
                    ScreenShareButton_Click(this, new RoutedEventArgs());
                    break;
            }
        }));
        return IntPtr.Zero;
    }

    private static HotkeySettings LoadHotkeySettings()
    {
        var defaults = new HotkeySettings();
        try
        {
            if (!File.Exists(HotkeySettingsFilePath)) return defaults;
            var settings = JsonSerializer.Deserialize<HotkeySettings>(File.ReadAllText(HotkeySettingsFilePath));
            if (settings == null ||
                settings.Microphone == null || settings.Deafen == null || settings.ScreenShare == null ||
                !IsValidHotkey(settings.Microphone) || !IsValidHotkey(settings.Deafen) ||
                !IsValidHotkey(settings.ScreenShare) || !HotkeySettingsAreUnique(settings))
                return defaults;
            return settings;
        }
        catch
        {
            return defaults;
        }
    }

    private static bool IsValidHotkey(HotkeyGesture gesture)
    {
        const uint allowedModifiers = HotkeyModAlt | HotkeyModControl | HotkeyModShift | HotkeyModWindows;
        return gesture.VirtualKey != 0 &&
            (gesture.Modifiers & allowedModifiers) != 0 &&
            (gesture.Modifiers & ~allowedModifiers) == 0;
    }

    private static bool HotkeySettingsAreUnique(HotkeySettings settings)
    {
        var gestures = new[] { settings.Microphone, settings.Deafen, settings.ScreenShare };
        return gestures.Select(x => (x.Modifiers, x.VirtualKey)).Distinct().Count() == gestures.Length;
    }

    private static void SaveHotkeySettings(HotkeySettings settings)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(HotkeySettingsFilePath)!);
        File.WriteAllText(HotkeySettingsFilePath,
            JsonSerializer.Serialize(settings, new JsonSerializerOptions { WriteIndented = true }), Encoding.UTF8);
    }

    private static HotkeyGesture GetHotkey(HotkeySettings settings, string action) => action switch
    {
        "Microphone" => settings.Microphone,
        "Deafen" => settings.Deafen,
        "ScreenShare" => settings.ScreenShare,
        _ => throw new ArgumentOutOfRangeException(nameof(action))
    };

    private static void SetHotkey(HotkeySettings settings, string action, HotkeyGesture gesture)
    {
        switch (action)
        {
            case "Microphone": settings.Microphone = gesture; break;
            case "Deafen": settings.Deafen = gesture; break;
            case "ScreenShare": settings.ScreenShare = gesture; break;
            default: throw new ArgumentOutOfRangeException(nameof(action));
        }
    }

    private static string GetHotkeyActionName(string action) => action switch
    {
        "Microphone" => "Микрофон",
        "Deafen" => "Наушники",
        "ScreenShare" => "Демонстрация экрана",
        _ => action
    };

    private static string FormatHotkey(HotkeyGesture gesture)
    {
        var parts = new List<string>();
        if ((gesture.Modifiers & HotkeyModControl) != 0) parts.Add("Ctrl");
        if ((gesture.Modifiers & HotkeyModShift) != 0) parts.Add("Shift");
        if ((gesture.Modifiers & HotkeyModAlt) != 0) parts.Add("Alt");
        if ((gesture.Modifiers & HotkeyModWindows) != 0) parts.Add("Win");

        var key = KeyInterop.KeyFromVirtualKey((int)gesture.VirtualKey);
        var keyCode = (int)key;
        if (keyCode >= (int)Key.D0 && keyCode <= (int)Key.D9)
            parts.Add((keyCode - (int)Key.D0).ToString());
        else if (keyCode >= (int)Key.NumPad0 && keyCode <= (int)Key.NumPad9)
            parts.Add("Num " + (keyCode - (int)Key.NumPad0));
        else
            parts.Add(key == Key.None ? $"Key {gesture.VirtualKey:X2}" : key.ToString());

        return string.Join(" + ", parts);
    }

    private static bool IsModifierKey(Key key) => key is
        Key.LeftCtrl or Key.RightCtrl or Key.LeftShift or Key.RightShift or
        Key.LeftAlt or Key.RightAlt or Key.LWin or Key.RWin;

    private static uint GetHotkeyModifiers(ModifierKeys modifiers)
    {
        uint result = 0;
        if ((modifiers & ModifierKeys.Control) != 0) result |= HotkeyModControl;
        if ((modifiers & ModifierKeys.Shift) != 0) result |= HotkeyModShift;
        if ((modifiers & ModifierKeys.Alt) != 0) result |= HotkeyModAlt;
        if ((modifiers & ModifierKeys.Windows) != 0) result |= HotkeyModWindows;
        return result;
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint virtualKey);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    private void UnregisterGlobalHotkeys()
    {
        var handle = new WindowInteropHelper(this).Handle;
        if (handle == IntPtr.Zero) return;
        UnregisterHotKey(handle, HotkeyMicrophoneId);
        UnregisterHotKey(handle, HotkeyDeafenId);
        UnregisterHotKey(handle, HotkeyScreenShareId);
    }

    private bool TryRegisterHotkeys(HotkeySettings settings, out string error)
    {
        error = "";
        var handle = new WindowInteropHelper(this).Handle;
        if (handle == IntPtr.Zero)
        {
            error = "Не удалось получить окно для регистрации горячих клавиш.";
            return false;
        }

        UnregisterGlobalHotkeys();
        var entries = new (int Id, string Name, HotkeyGesture Gesture)[]
        {
            (HotkeyMicrophoneId, "Микрофон", settings.Microphone),
            (HotkeyDeafenId, "Наушники", settings.Deafen),
            (HotkeyScreenShareId, "Демонстрация экрана", settings.ScreenShare)
        };

        foreach (var entry in entries)
        {
            if (RegisterHotKey(handle, entry.Id, entry.Gesture.Modifiers | HotkeyModNoRepeat, entry.Gesture.VirtualKey))
                continue;

            var code = Marshal.GetLastWin32Error();
            UnregisterGlobalHotkeys();
            error = $"Не удалось назначить {FormatHotkey(entry.Gesture)} для действия «{entry.Name}»: комбинация уже занята другой программой (код {code}). Выбери другую комбинацию.";
            return false;
        }

        return true;
    }

    private void ApplyGlobalHotkeys()
    {
        if (!TryRegisterHotkeys(_hotkeySettings, out var error) && StatusText != null)
            StatusText.Text = error;
    }
    private async Task CheckForUpdatesAsync()
    {
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("KIRI-Voice-Updater");
            http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
            var json = await http.GetStringAsync("https://api.github.com/repos/Bahilox/KIRI-Voice/releases/latest");
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var remoteVersionText = (root.GetProperty("tag_name").GetString() ?? "").TrimStart('v', 'V');
            if (!Version.TryParse(remoteVersionText, out var parsedRemoteVersion)) return;

            // Normalize short tags such as 5.9 to four components before comparing
            // against AssemblyVersion values such as 5.8.0.0.
            var remoteVersion = new Version(parsedRemoteVersion.Major, parsedRemoteVersion.Minor,
                Math.Max(0, parsedRemoteVersion.Build), Math.Max(0, parsedRemoteVersion.Revision));
            var assemblyVersion = typeof(MainWindow).Assembly.GetName().Version ?? new Version(0, 0, 0, 0);
            var currentVersion = new Version(assemblyVersion.Major, assemblyVersion.Minor,
                Math.Max(0, assemblyVersion.Build), Math.Max(0, assemblyVersion.Revision));
            if (remoteVersion <= currentVersion) return;
            if (string.Equals(_dismissedUpdateVersion, remoteVersionText, StringComparison.OrdinalIgnoreCase)) return;
            if (string.Equals(_availableUpdateVersion, remoteVersionText, StringComparison.OrdinalIgnoreCase) &&
                UpdateBanner.Visibility == Visibility.Visible) return;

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
        catch
        {
            // A temporary GitHub/network failure must not interrupt voice chat.
            // The timer will retry automatically.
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
        _dismissedUpdateVersion = _availableUpdateVersion;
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
            _webrtc.StatusChanged += message => Dispatcher.Invoke(() => StatusText.Text = message);
            _voiceChat = new VoiceChatService(SendVoiceRelayAudioAsync, _selectedInputDeviceIndex, _selectedOutputDeviceIndex);
            _voiceChat.StatusChanged += message => Dispatcher.BeginInvoke(new Action(() => StatusText.Text = message));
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
            if (_voiceChat != null) { await _voiceChat.DisposeAsync(); _voiceChat = null; }
            if (_webrtc != null) { await _webrtc.DisposeAsync(); _webrtc = null; }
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

    private Task SendVoiceRelayAudioAsync(byte[] audio) => SendMediaRelayPacketAsync(1, audio);

    private async Task SendMediaRelayPacketAsync(byte mediaType, byte[] data)
    {
        var socket = _relaySocket;
        if (socket == null || socket.State != WebSocketState.Open || data.Length == 0)
            return;
        if (mediaType == 2 && _webrtc?.NeedsScreenRelay != true)
            return;

        var packet = new byte[data.Length + 5];
        packet[0] = (byte)'K';
        packet[1] = (byte)'I';
        packet[2] = (byte)'R';
        packet[3] = (byte)'1';
        packet[4] = mediaType;
        Buffer.BlockCopy(data, 0, packet, 5, data.Length);

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var lockAcquired = false;
        try
        {
            await _relaySendLock.WaitAsync(timeout.Token);
            lockAcquired = true;
            if (ReferenceEquals(socket, _relaySocket) && socket.State == WebSocketState.Open)
                await socket.SendAsync(packet, WebSocketMessageType.Binary, true, timeout.Token);
        }
        catch (Exception ex) when (ex is WebSocketException or ObjectDisposedException or OperationCanceledException)
        {
            // The relay may close while a voice frame is queued; the next frame can retry.
        }
        finally
        {
            if (lockAcquired) _relaySendLock.Release();
        }
    }

    private void HandleMediaRelayFrame(byte[] frame)
    {
        if (frame.Length < 8 || frame[0] != (byte)'K' || frame[1] != (byte)'I' ||
            frame[2] != (byte)'R' || frame[3] != (byte)'1')
            return;

        var senderLength = frame[4];
        if (senderLength == 0 || senderLength > 64)
            return;
        var typeOffset = 5 + senderLength;
        var dataOffset = typeOffset + 1;
        if (frame.Length <= dataOffset)
            return;

        var senderId = Encoding.ASCII.GetString(frame, 5, senderLength);
        if (senderId == _friendCode)
            return;

        var mediaType = frame[typeOffset];
        var dataLength = frame.Length - dataOffset;
        if (mediaType == 1)
        {
            if (dataLength > 4096)
                return;
            if (_webrtc?.HasRecentAudio(senderId, TimeSpan.FromMilliseconds(700)) != true)
                _voiceChat?.PlayReceivedAudio(senderId, frame.AsSpan(dataOffset).ToArray());
        }
        else if (mediaType == 2)
        {
            if (dataLength > 60 * 1024)
                return;
            if (_webrtc?.IsScreenChannelOpen(senderId) != true)
            {
                var image = frame.AsSpan(dataOffset).ToArray();
                Dispatcher.BeginInvoke(new Action(() => ShowScreenFrame(senderId, image)));
            }
        }
    }

    private async Task ReceiveRelayMessagesAsync(ClientWebSocket socket)
    {
        using var attachments = new AttachmentStore();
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
                    if (message.Length + result.Count > 64 * 1024) throw new InvalidDataException("Слишком большое сообщение сервера.");
                    message.Write(buffer, 0, result.Count);
                }
                while (!result.EndOfMessage);

                var payload = message.ToArray();
                if (result.MessageType == WebSocketMessageType.Binary)
                {
                    HandleMediaRelayFrame(payload);
                    continue;
                }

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
                        _ = Dispatcher.BeginInvoke(new Action(() => UpdateHostStatus()));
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
                else if (text.StartsWith("FILE|"))
                {
                    var separator = text.IndexOf('|', 5);
                    if (separator > 5)
                    {
                        var senderId = text[5..separator];
                        try
                        {
                            var saved = attachments.Receive(senderId, text[(separator + 1)..]);
                            if (saved != null) Dispatcher.Invoke(() => AddAttachmentMessage(senderId, saved));
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or FormatException or ArgumentException)
                        { Dispatcher.Invoke(() => StatusText.Text = "Не удалось получить вложение: " + ex.Message); }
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