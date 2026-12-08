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

    private sealed class ScreenStreamState
    {
        public required BitmapImage Frame { get; set; }
        public DateTime LastFrameUtc { get; set; }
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
    private readonly SemaphoreSlim _presenceConnectLock = new(1, 1);
    private DispatcherTimer? _presenceReconnectTimer;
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
    private string _activeRoomId = "";
    private string _roomHostMode = "auto";
    private long _lastHostPingTicks;
    private readonly Dictionary<string, ScreenStreamState> _screenStreams = new(StringComparer.OrdinalIgnoreCase);
    private DispatcherTimer? _screenStreamCleanupTimer;
    private string _selectedScreenParticipantId = "";
    private Window? _screenShareFullscreenWindow;
    private Image? _screenShareFullscreenImage;
    private readonly HashSet<string> _roomParticipants = new(StringComparer.OrdinalIgnoreCase);
    private DispatcherTimer? _aloneRoomTimer;
    private DateTime? _aloneRoomSinceUtc;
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
    private static string NoiseSuppressionFilePath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "KIRI Voice", "noise-suppression.txt");
    private static string AvatarFilePath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "KIRI Voice", "avatar.jpg");
    private static string HotkeySettingsFilePath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "KIRI Voice", "hotkeys.json");

    public MainWindow()
    {
        InitializeComponent();
        _screenStreamCleanupTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _screenStreamCleanupTimer.Tick += (_, _) => CleanupInactiveScreenStreams();
        _screenStreamCleanupTimer.Start();
        AppVersionText.Text = $"KIRI Voice · Версия {typeof(App).Assembly.GetName().Version?.ToString(3)}";
        _hotkeySettings = LoadHotkeySettings();
        _profileName = LoadProfileName();
        _friendCode = LoadOrCreateFriendCode();
        _selectedInputDeviceIndex = LoadInputDeviceIndex();
        _selectedOutputDeviceIndex = LoadOutputDeviceIndex();
        InitializeAudioPopup();
        NoiseSuppressionCheck.IsChecked = LoadNoiseSuppressionSetting(); NoiseStrengthSlider.Value = LoadNoiseStrength(); MicSettingsPopup.Opened += (_,_) => StartNoiseMeter(); MicSettingsPopup.Closed += (_,_) => StopNoiseMeter();
        _myAvatarBytes = LoadAvatarBytes();
        _friends.AddRange(LoadFriends());
        var normalizedFriendNames = false;
        for (var i = 0; i < _friends.Count; i++)
        {
            var friend = _friends[i];
            var profileDisplayName = !string.IsNullOrWhiteSpace(friend.ProfileName)
                ? friend.ProfileName.Trim()
                : friend.Id[..Math.Min(8, friend.Id.Length)];
            if (!string.Equals(friend.Name, profileDisplayName, StringComparison.Ordinal))
            {
                _friends[i] = friend with { Name = profileDisplayName };
                normalizedFriendNames = true;
            }
            if (friend.AvatarBytes is { Length: > 0 } avatar)
                _participantAvatarBytes[friend.Id] = avatar;
            if (!string.IsNullOrWhiteSpace(friend.ProfileName))
                _participantNames[friend.Id] = friend.ProfileName;
        }
        if (normalizedFriendNames)
        {
            try { SaveFriends(); } catch { }
        }
        ProfileNameText.Text = _profileName;
        UserNameBox.Text = _profileName;
        if (_myAvatarBytes != null) ProfileAvatarImage.Source = CreateAvatarImage(_myAvatarBytes);
        _participantAvatarBytes[_friendCode] = _myAvatarBytes ?? Array.Empty<byte>();
        ProfileNameText.ToolTip = $"ID друга: {_friendCode}";
        UpdateMicrophoneAppearance();
        SetVoiceUiVisibility(false);
        RefreshFriends();
        InitializeChatUi();
        _presenceReconnectTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(10) };
        _presenceReconnectTimer.Tick += async (_, _) =>
        {
            if (_presenceSocket?.State != WebSocketState.Open)
                await ConnectPresenceAsync();
        };
        Loaded += async (_, _) =>
        {
            await ConnectPresenceAsync();
            _presenceReconnectTimer.Start();
            await CheckForUpdatesAsync();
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

    private async Task JoinRoomAsync(string roomId, string displayName, string? directPeerId = null)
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
            ApplyNoiseSettings(); _voiceChat.StatusChanged += message => Dispatcher.BeginInvoke(new Action(() => StatusText.Text = message));
            _voiceChat.SpeakingChanged += (participantId, speaking) =>
                Dispatcher.BeginInvoke(new Action(() => SetParticipantSpeaking(string.IsNullOrWhiteSpace(participantId) ? _friendCode : participantId, speaking)));
            _webrtc.SpeakingChanged += (participantId, speaking) =>
                Dispatcher.BeginInvoke(new Action(() => SetParticipantSpeaking(string.IsNullOrWhiteSpace(participantId) ? _friendCode : participantId, speaking)));
            _webrtc.FileDataReceived += HandleP2PFileData;
            _webrtc.ScreenFrameReceived += (participantId, frame) =>
                Dispatcher.BeginInvoke(new Action(() => ShowScreenFrame(participantId, frame)));
            _roomDirectPeerId = directPeerId;
            _roomConversationId = "";
            _participantNames.Clear();
            foreach (var friend in _friends)
                if (!string.IsNullOrWhiteSpace(friend.ProfileName))
                    _participantNames[friend.Id] = friend.ProfileName;
            _participantNames[_friendCode] = _profileName;
            _roomParticipants.Clear();
            _roomParticipants.Add(_friendCode);
            _roomConversationParticipantIds.Clear();
            _roomConversationParticipantIds.Add(_friendCode);
            if (!string.IsNullOrWhiteSpace(directPeerId))
                Dispatcher.Invoke(() => OpenDirectChat(directPeerId));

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
                AddCallParticipantButton.Visibility = Visibility.Visible;
                MainTabs.SelectedIndex = 1;
                ConnectedServerNameText.Text = displayName;
                VoiceRoomTitleText.Text = "Голосовая связь подключена";
                VoiceRoomSubtitleText.Text = displayName;
                if (string.IsNullOrWhiteSpace(_activeConversationId)) ChatRoomNameText.Text = displayName;
                ConnectedServerStatusText.Text = "Подключено · ожидаем участников";
                PeerNameText.Text = $"Комната: {displayName}";
                PeerDetailsText.Text = $"Сервер сигнализации: {serverUri.Host}";
                CallStatusText.Text = "WebSocket-соединение установлено";
                StatusText.Text = $"Подключено к комнате «{displayName}».";
                RoomIdBox.Text = "";
                RefreshParticipants();
                SetChatInputEnabled(!string.IsNullOrWhiteSpace(_activeConversationId));
                UpdateAloneRoomTimer();
            });
            StartHostQualityMonitor();
            _ = ReceiveRelayMessagesAsync(socket);
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (!_microphoneEnabled)
                    MicrophoneButton_Click(this, new RoutedEventArgs());
            }));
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
                        foreach (var id in peers)
                        {
                            _roomParticipants.Add(id);
                            _roomConversationParticipantIds.Add(id);
                        }
                        UpdateRoomChatConversation();
                        RefreshParticipants();
                        SetChatInputEnabled(!string.IsNullOrWhiteSpace(_activeConversationId));
                        UpdateAloneRoomTimer();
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
                            UpdateRoomChatConversation();
                            UpdateSavedFriendProfile(peerId, profileName: peerName);
                            RefreshParticipants();
                            SetChatInputEnabled(!string.IsNullOrWhiteSpace(_activeConversationId));
                        });
                    }
                }
                else if (text.StartsWith("AVATAR|"))
                {
                    var separator = text.IndexOf('|', 7);
                    if (separator > 7 && text.Length <= 64 * 1024)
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
                                    {
                                        _participantAvatarBytes.Remove(peerId);
                                        UpdateSavedFriendProfile(peerId, clearAvatar: true);
                                    }
                                    else
                                    {
                                        _participantAvatarBytes[peerId] = bytes;
                                        UpdateSavedFriendProfile(peerId, avatarBytes: bytes);
                                    }
                                    RefreshParticipants();
                                    SetChatInputEnabled(!string.IsNullOrWhiteSpace(_activeConversationId));
                                });
                            }
                        }
                        catch (FormatException) { }
                    }
                }
                else if (text.StartsWith("FILE_OFFER|", StringComparison.Ordinal))
                {
                    var separator = text.IndexOf('|', 11);
                    if (separator > 11)
                        HandleP2PFileOffer(text[11..separator], text[(separator + 1)..]);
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
                        _roomConversationParticipantIds.Add(peerId);
                        if (!_participantNames.ContainsKey(peerId)) _participantNames[peerId] = FindFriendName(peerId) ?? peerId[..Math.Min(8, peerId.Length)];
                        UpdateRoomChatConversation();
                        RefreshParticipants();
                        SetChatInputEnabled(!string.IsNullOrWhiteSpace(_activeConversationId));
                        UpdateAloneRoomTimer();
                        ConnectedServerStatusText.Text = $"Участников: {_roomParticipants.Count}";
                        PeerNameText.Text = $"Комната: {RoomIdBox.Text.Trim()}";
                        PeerDetailsText.Text = "Новый участник подключился. Он инициирует прямое соединение.";
                        StatusText.Text = $"В комнате появился участник: {peerId}";
                    });

                    // Re-announce our profile to the newcomer. This also keeps late joins
                    // working with older relay instances that do not retain profile snapshots.
                    try
                    {
                        await SendRoomTextAsync("PROFILE|" + _profileName.Replace("|", ""));
                        await SendRoomTextAsync("AVATAR|" + _friendCode + "|" +
                            (_myAvatarBytes is { Length: > 0 } ? Convert.ToBase64String(_myAvatarBytes) : ""));
                    }
                    catch { }
                }
                else if (text.StartsWith("LEAVE|"))
                {
                    Dispatcher.Invoke(() =>
                    {
                        _roomParticipants.Remove(text[6..]);
                        if (_currentRoomHostId == text[6..]) _currentRoomHostId = "";
                        RemoveScreenStream(text[6..]);
                        SetParticipantSpeaking(text[6..], false);
                        RefreshParticipants();
                        SetChatInputEnabled(!string.IsNullOrWhiteSpace(_activeConversationId));
                        UpdateAloneRoomTimer();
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
                _aloneRoomTimer?.Stop();
                _aloneRoomSinceUtc = null;
                _currentRoomHostId = "";
                _relaySocket = null;
                Dispatcher.Invoke(() =>
                {
                    NetworkStatusText.Text = _presenceSocket?.State == WebSocketState.Open ? "● На связи" : "● Не подключён";
                    NetworkStatusText.Foreground = _presenceSocket?.State == WebSocketState.Open ? Brushes.LightGreen : Brushes.Orange;
                    ProfileStatusText.Text = _presenceSocket?.State == WebSocketState.Open ? "Готов принимать сообщения и звонки" : "Не в сети";
                    CallStatusText.Text = "Соединение с сервером закрыто";
                    SetVoiceUiVisibility(false);
                    DisconnectCallButton.Visibility = Visibility.Collapsed;
                    AddCallParticipantButton.Visibility = Visibility.Collapsed;
                    ConnectedServerPanel.Visibility = Visibility.Collapsed;
                    _roomParticipants.Clear();
                    _roomConversationId = "";
                    _roomDirectPeerId = null;
                    _speakingParticipants.Clear();
                    RefreshParticipants();
                    SetChatInputEnabled(!string.IsNullOrWhiteSpace(_activeConversationId));
                });
            }
            socket.Dispose();
        }
    }

    private void UpdateAloneRoomTimer()
    {
        if (_relaySocket?.State != WebSocketState.Open)
        {
            _aloneRoomSinceUtc = null;
            _aloneRoomTimer?.Stop();
            return;
        }

        if (_roomParticipants.Count > 1)
        {
            _aloneRoomSinceUtc = null;
            return;
        }

        _aloneRoomSinceUtc ??= DateTime.UtcNow;
        if (_aloneRoomTimer != null) return;

        _aloneRoomTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(10) };
        _aloneRoomTimer.Tick += (_, _) =>
        {
            if (_relaySocket?.State != WebSocketState.Open)
            {
                _aloneRoomTimer?.Stop();
                _aloneRoomSinceUtc = null;
                return;
            }

            if (_roomParticipants.Count > 1)
            {
                _aloneRoomSinceUtc = null;
                return;
            }

            if (_aloneRoomSinceUtc is DateTime since &&
                DateTime.UtcNow - since >= TimeSpan.FromMinutes(15))
            {
                _aloneRoomTimer?.Stop();
                _aloneRoomSinceUtc = null;
                StatusText.Text = "Вы находились в комнате одни более 15 минут. Комната отключена автоматически.";
                DisconnectButton_Click(this, new RoutedEventArgs());
            }
        };
        _aloneRoomTimer.Start();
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
        var hostName = GetParticipantDisplayName(_currentRoomHostId);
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
        var currentName = GetParticipantDisplayName(_currentRoomHostId);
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
            var display = GetParticipantDisplayName(id);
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
        _aloneRoomTimer?.Stop();
        _aloneRoomSinceUtc = null;
                _aloneRoomTimer?.Stop();
                _aloneRoomSinceUtc = null;
        _currentRoomHostId = "";
        _microphoneEnabled = false;
        _isDeafened = false;
        SetVoiceUiVisibility(false);
        UpdateMicrophoneAppearance();
        DisconnectCallButton.Visibility = Visibility.Collapsed;
                    AddCallParticipantButton.Visibility = Visibility.Collapsed;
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
        NetworkStatusText.Text = _presenceSocket?.State == WebSocketState.Open ? "● На связи" : "● Не подключён";
        NetworkStatusText.Foreground = _presenceSocket?.State == WebSocketState.Open ? Brushes.LightGreen : Brushes.Orange;
        ProfileStatusText.Text = _presenceSocket?.State == WebSocketState.Open ? "Готов принимать сообщения и звонки" : "Не в сети";
        ConnectedServerPanel.Visibility = Visibility.Collapsed;
        VoiceRoomTitleText.Text = "Голосовая связь";
        VoiceRoomSubtitleText.Text = "Ожидание участников";
        _roomConversationId = "";
        _roomDirectPeerId = null;
        SetChatInputEnabled(!string.IsNullOrWhiteSpace(_activeConversationId));
        DisconnectCallButton.Visibility = Visibility.Collapsed;
                    AddCallParticipantButton.Visibility = Visibility.Collapsed;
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
                string? startWarning = null;
                if (_localVoiceChat != null)
                {
                    _localVoiceChat.StartMicrophone();
                }
                else
                {
                    var started = false;
                    var errors = new List<string>();
                    if (_webrtc != null)
                    {
                        try { await _webrtc.StartMicrophoneAsync(); started = true; }
                        catch (Exception ex) { errors.Add("P2P: " + ex.Message); }
                    }
                    if (_voiceChat != null)
                    {
                        try { _voiceChat.StartMicrophone(); started = true; }
                        catch (Exception ex) { errors.Add("Резервный канал: " + ex.Message); }
                    }
                    if (!started)
                        throw new InvalidOperationException(string.Join("; ", errors));
                    if (errors.Count > 0)
                        startWarning = string.Join("; ", errors);
                }

                _microphoneEnabled = true;
                MicrophoneButton.Content = "Микрофон: вкл.";
                MicrophoneButton.Background = Brushes.ForestGreen;
                UpdateMicrophoneAppearance();
                StatusText.Text = startWarning == null
                    ? "Микрофон включён. Если прямой WebRTC-канал недоступен, используется резервная передача."
                    : "Микрофон включён через доступный канал. " + startWarning;
            }
            else
            {
                if (_localVoiceChat != null)
                    _localVoiceChat.StopMicrophone();
                else
                {
                    try { if (_webrtc != null) await _webrtc.StopMicrophoneAsync(); }
                    finally { _voiceChat?.StopMicrophone(); }
                }
                _microphoneEnabled = false;
                MicrophoneButton.Content = "Микрофон: выкл.";
                UpdateMicrophoneAppearance();
                StatusText.Text = "Микрофон выключен.";
            }
        }
        catch (Exception ex)
        {
            _microphoneEnabled = false;
            try { _voiceChat?.StopMicrophone(); } catch { }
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

    private FriendContact? FindFriend(string id) =>
        _friends.FirstOrDefault(friend => string.Equals(friend.Id, id, StringComparison.OrdinalIgnoreCase));

    private string? FindFriendName(string id)
    {
        var friend = FindFriend(id);
        return !string.IsNullOrWhiteSpace(friend?.ProfileName) ? friend.ProfileName : friend?.Name;
    }

    private string GetParticipantDisplayName(string id)
    {
        if (string.Equals(id, _friendCode, StringComparison.OrdinalIgnoreCase))
            return _profileName;
        var friendName = FindFriendName(id);
        if (!string.IsNullOrWhiteSpace(friendName))
            return friendName;
        if (_participantNames.TryGetValue(id, out var profileName) && !string.IsNullOrWhiteSpace(profileName))
            return profileName;
        return id[..Math.Min(8, id.Length)];
    }

    private void UpdateSavedFriendProfile(string id, string? profileName = null, byte[]? avatarBytes = null, bool clearAvatar = false)
    {
        var index = _friends.FindIndex(friend => string.Equals(friend.Id, id, StringComparison.OrdinalIgnoreCase));
        if (index < 0) return;
        var current = _friends[index];
        var nextProfileName = string.IsNullOrWhiteSpace(profileName) ? current.ProfileName : profileName.Trim();
        var avatarChanged = clearAvatar
            ? current.AvatarBytes is not null
            : avatarBytes is not null && (current.AvatarBytes is null || !current.AvatarBytes.SequenceEqual(avatarBytes));
        var nextName = string.IsNullOrWhiteSpace(nextProfileName) ? current.Name : nextProfileName;
        if (string.Equals(current.ProfileName, nextProfileName, StringComparison.Ordinal) &&
            string.Equals(current.Name, nextName, StringComparison.Ordinal) && !avatarChanged)
            return;
        _friends[index] = current with
        {
            Name = nextName,
            ProfileName = nextProfileName,
            AvatarBytes = clearAvatar ? null : avatarBytes ?? current.AvatarBytes
        };
        try
        {
            SaveFriends();
            RefreshFriends();
            RefreshActiveChatNames();
            RefreshGroupChats();
        }
        catch (Exception ex)
        {
            StatusText.Text = "Не удалось сохранить данные друга: " + ex.Message;
        }
    }

    private async Task ConnectPresenceAsync()
    {
        await _presenceConnectLock.WaitAsync();
        ClientWebSocket? socket = null;
        try
        {
            if (_presenceSocket?.State == WebSocketState.Open) return;
            if (_presenceSocket != null)
            {
                try { _presenceSocket.Abort(); } catch { }
                _presenceSocket.Dispose();
                _presenceSocket = null;
            }

            var address = RelayAddressBox.Text.Trim().TrimEnd('/');
            if (!Uri.TryCreate(address, UriKind.Absolute, out var baseUri)) return;
            var builder = new UriBuilder(baseUri) { Path = "/presence/" + Uri.EscapeDataString(_friendCode) };
            socket = new ClientWebSocket();
            socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
            _presenceSocket = socket;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            await socket.ConnectAsync(builder.Uri, timeout.Token);
            _ = ReceivePresenceMessagesAsync(socket);
            await SendPresenceTextAsync("PROFILE|" + _profileName.Replace("|", ""));
            foreach (var friend in _friends)
                await SendPresenceTextAsync("WATCH|" + friend.Id);
            NetworkStatusText.Text = "● На связи";
            NetworkStatusText.Foreground = Brushes.LightGreen;
            ProfileStatusText.Text = "Готов принимать сообщения и звонки";
        }
        catch (Exception ex)
        {
            if (ReferenceEquals(_presenceSocket, socket))
                _presenceSocket = null;
            try { socket?.Abort(); socket?.Dispose(); } catch { }
            NetworkStatusText.Text = "● Нет связи с сервером";
            NetworkStatusText.Foreground = Brushes.Orange;
            ProfileStatusText.Text = "Сообщения и звонки недоступны";
            StatusText.Text = "Не удалось подключить список друзей: " + ex.Message;
        }
        finally
        {
            _presenceConnectLock.Release();
        }
    }
    private async Task ReceivePresenceMessagesAsync(ClientWebSocket socket)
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
                    if (result.MessageType == WebSocketMessageType.Close) return;
                    if (message.Length + result.Count > 24 * 1024) throw new InvalidDataException("Слишком большое сообщение чата.");
                    message.Write(buffer, 0, result.Count);
                } while (!result.EndOfMessage);

                var text = Encoding.UTF8.GetString(message.ToArray());
                if (text.StartsWith("READY|"))
                {
                    Dispatcher.Invoke(() =>
                    {
                        NetworkStatusText.Text = "● На связи";
                        NetworkStatusText.Foreground = Brushes.LightGreen;
                        ProfileStatusText.Text = "Готов принимать сообщения и звонки";
                    });
                }
                else if (text.StartsWith("PROFILE|", StringComparison.Ordinal))
                {
                    var parts = text.Split('|', 3);
                    if (parts.Length == 3 && IsFriendCodeValue(parts[1]) &&
                        !string.Equals(parts[1], _friendCode, StringComparison.OrdinalIgnoreCase))
                    {
                        var peerId = parts[1];
                        var peerName = parts[2].Trim().Normalize(NormalizationForm.FormC);
                        if (peerName.Length is > 0 and <= 32 && !peerName.Any(char.IsControl))
                        {
                            Dispatcher.Invoke(() =>
                            {
                                _participantNames[peerId] = peerName;
                                UpdateSavedFriendProfile(peerId, profileName: peerName);
                                UpdateSavedGroupParticipantNames(peerId);
                                RefreshParticipants();
                            });
                        }
                    }
                }
                else if (text.StartsWith("DM|", StringComparison.Ordinal))
                {
                    var parts = text.Split('|', 3);
                    if (parts.Length == 3) Dispatcher.Invoke(() => HandleIncomingDirectChat(parts[1], parts[2]));
                }
                else if (text.StartsWith("GDM|", StringComparison.Ordinal))
                {
                    var parts = text.Split('|', 4);
                    if (parts.Length == 4) Dispatcher.Invoke(() => HandleIncomingGroupChat(parts[1], parts[2], parts[3]));
                }
                else if (text.StartsWith("DM_OFFLINE|", StringComparison.Ordinal) || text.StartsWith("GDM_OFFLINE|", StringComparison.Ordinal))
                {
                    Dispatcher.Invoke(() => HandleChatDeliveryFailure(text));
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
                    var callerDisplayName = await Dispatcher.InvokeAsync(() => FindFriendName(callerId) ?? callerName);
                    var decision = await Dispatcher.InvokeAsync(() =>
                    {
                        if (_relaySocket != null)
                        {
                            MessageBox.Show(this, "Сначала заверши текущий звонок.", "Входящий звонок", MessageBoxButton.OK, MessageBoxImage.Information);
                            return MessageBoxResult.No;
                        }
                        return ShowIncomingCall(callerId, callerDisplayName) ? MessageBoxResult.Yes : MessageBoxResult.No;
                    });
                    if (decision == MessageBoxResult.Yes)
                        await JoinRoomAsync(roomId, "Звонок от " + callerDisplayName, callerId);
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
                    ProfileStatusText.Text = "Нет связи для сообщений и звонков";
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


    private async void AddCallParticipantButton_Click(object sender, RoutedEventArgs e)
    {
        if (_relaySocket?.State != WebSocketState.Open || string.IsNullOrWhiteSpace(_activeRoomId))
        {
            StatusText.Text = "Сначала начни голосовой звонок.";
            return;
        }
        if (_roomParticipants.Count >= 5)
        {
            StatusText.Text = "В комнате уже максимальное количество участников — 5.";
            return;
        }

        var available = _friends
            .Where(friend => !_roomParticipants.Contains(friend.Id))
            .OrderBy(friend => friend.ProfileName ?? friend.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
        if (available.Count == 0)
        {
            MessageBox.Show(this, "Нет друзей, которых можно добавить. Все друзья уже в комнате или список друзей пуст.",
                "Добавить участника", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var dialog = new Window
        {
            Title = "Добавить участника в звонок",
            Owner = this,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Width = 340,
            SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize,
            Background = new SolidColorBrush(Color.FromRgb(33, 25, 43)),
            Foreground = Brushes.White
        };
        var panel = new StackPanel { Margin = new Thickness(18) };
        panel.Children.Add(new TextBlock { Text = "КОГО ПРИГЛАСИТЬ?", Foreground = new SolidColorBrush(Color.FromRgb(214, 190, 224)), FontSize = 11, FontWeight = FontWeights.Bold, Margin = new Thickness(0,0,0,10) });
        foreach (var friend in available)
        {
            var row = new Grid { Margin = new Thickness(0, 3, 0, 3) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var name = new TextBlock { Text = friend.ProfileName ?? friend.Name, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0,0,10,0) };
            var invite = new Button { Content = "Пригласить", Tag = friend.Id, Padding = new Thickness(10,5,10,5), Background = new SolidColorBrush(Color.FromRgb(166,75,195)), Foreground = Brushes.White, BorderThickness = new Thickness(0) };
            invite.Click += async (_, _) =>
            {
                if (_roomParticipants.Count >= 5) { StatusText.Text = "Комната заполнена."; return; }
                invite.IsEnabled = false;
                try
                {
                    if (_presenceSocket?.State != WebSocketState.Open) await ConnectPresenceAsync();
                    await SendPresenceTextAsync($"CALL|{friend.Id}|{_activeRoomId}|{_profileName.Replace("|", "")}");
                    invite.Content = "Отправлено";
                    StatusText.Text = $"Приглашение отправлено: {friend.ProfileName ?? friend.Name}.";
                }
                catch (Exception ex)
                {
                    invite.IsEnabled = true;
                    StatusText.Text = "Не удалось отправить приглашение: " + ex.Message;
                }
            };
            Grid.SetColumn(invite, 1);
            row.Children.Add(name);
            row.Children.Add(invite);
            panel.Children.Add(row);
        }
        var close = new Button { Content = "Закрыть", Padding = new Thickness(10,6,10,6), Margin = new Thickness(0,12,0,0), HorizontalAlignment = HorizontalAlignment.Right };
        close.Click += (_, _) => dialog.Close();
        panel.Children.Add(close);
        dialog.Content = panel;
        dialog.ShowDialog();
    }
    private void AddParticipantFriendButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button button && button.Tag is string id)
            AddFriendByCode(id, GetParticipantDisplayName(id));
    }

    private void AddFriendByCode(string rawCode, string? suggestedName = null)
    {
        var id = rawCode.Trim().ToLowerInvariant();
        if (id.Length != 32 || !id.All(Uri.IsHexDigit))
        {
            StatusText.Text = "Код друга должен содержать ровно 32 шестнадцатеричных символа.";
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

        var publicName = suggestedName;
        if (string.IsNullOrWhiteSpace(publicName) && _participantNames.TryGetValue(id, out var remoteName))
            publicName = remoteName;
        publicName = string.IsNullOrWhiteSpace(publicName) ? null : publicName.Trim();
        var displayName = publicName ?? id[..8];
        byte[]? avatarBytes = _participantAvatarBytes.TryGetValue(id, out var receivedAvatar) && receivedAvatar.Length > 0
            ? receivedAvatar.ToArray() : null;

        _friends.Add(new FriendContact(id, displayName, publicName, avatarBytes));
        try { SaveFriends(); }
        catch (Exception ex)
        {
            _friends.RemoveAll(friend => friend.Id == id);
            StatusText.Text = "Не удалось сохранить друга: " + ex.Message;
            return;
        }

        RefreshFriends();
        RefreshParticipants();
        FriendCodeInput.Clear();
        _ = RequestFriendProfileAsync(id);
        StatusText.Text = $"Друг «{displayName}» добавлен.";
    }

    private void RefreshFriends()
    {
        if (FriendsPanel == null) return;
        FriendsPanel.Children.Clear();
        foreach (var friend in _friends.OrderBy(friend => !string.IsNullOrWhiteSpace(friend.ProfileName) ? friend.ProfileName : friend.Name, StringComparer.CurrentCultureIgnoreCase))
        {
            var row = new Border
            {
                Background = new SolidColorBrush(Color.FromRgb(41, 45, 55)),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(6),
                Margin = new Thickness(0, 0, 0, 6)
            };
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(40) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var friendDisplayName = !string.IsNullOrWhiteSpace(friend.ProfileName) ? friend.ProfileName : friend.Name;
            UIElement avatarContent;
            try
            {
                avatarContent = friend.AvatarBytes is { Length: > 0 } avatarBytes
                    ? new Image
                    {
                        Source = CreateAvatarImage(avatarBytes),
                        Width = 34,
                        Height = 34,
                        Stretch = Stretch.UniformToFill,
                        Clip = new EllipseGeometry(new Rect(0, 0, 34, 34))
                    }
                    : new TextBlock
                    {
                        Text = string.IsNullOrWhiteSpace(friendDisplayName) ? "?" : friendDisplayName[..1].ToUpperInvariant(),
                        Foreground = Brushes.White,
                        FontSize = 15,
                        FontWeight = FontWeights.Bold,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center
                    };
            }
            catch
            {
                avatarContent = new TextBlock
                {
                    Text = string.IsNullOrWhiteSpace(friendDisplayName) ? "?" : friendDisplayName[..1].ToUpperInvariant(),
                    Foreground = Brushes.White,
                    FontSize = 15,
                    FontWeight = FontWeights.Bold,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                };
            }

            var avatar = new Border
            {
                Width = 34,
                Height = 34,
                CornerRadius = new CornerRadius(17),
                ClipToBounds = true,
                Background = new SolidColorBrush(Color.FromRgb(73, 82, 130)),
                VerticalAlignment = VerticalAlignment.Center,
                Child = avatarContent
            };
            Grid.SetColumn(avatar, 0);
            grid.Children.Add(avatar);

            var label = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(2, 0, 2, 0) };
            label.Children.Add(new TextBlock
            {
                Text = friendDisplayName,
                Foreground = Brushes.White,
                FontSize = 11,
                FontWeight = FontWeights.SemiBold,
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            var secondary = !string.IsNullOrWhiteSpace(friend.ProfileName)
                ? "ID: " + friend.Id[..8]
                : "Ожидает имени профиля";
            label.Children.Add(new TextBlock
            {
                Text = secondary,
                Foreground = Brushes.Gray,
                FontSize = 9,
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            Grid.SetColumn(label, 1);
            grid.Children.Add(label);

var chatLabel = _unreadDirectMessages.TryGetValue(friend.Id, out var unread) && unread > 0
                ? $"Чат ({unread})"
                : "Чат";
            var chat = new Button
            {
                Content = chatLabel,
                Tag = friend.Id,
                Padding = new Thickness(5, 5, 5, 5),
                Margin = new Thickness(1, 0, 1, 0),
                FontSize = 9,
                ToolTip = "Открыть сохранённую переписку"
            };
            chat.Click += OpenFriendChatButton_Click;
            Grid.SetColumn(chat, 2);
            grid.Children.Add(chat);

            var call = new Button
            {
                Content = "Позвонить",
                Tag = friend.Id,
                Padding = new Thickness(5, 5, 5, 5),
                FontSize = 9
            };
            call.Click += CallFriendButton_Click;
            Grid.SetColumn(call, 3);
            grid.Children.Add(call);

            row.Child = grid;
            FriendsPanel.Children.Add(row);
        }
        if (_friends.Count == 0)
            FriendsPanel.Children.Add(new TextBlock
            {
                Text = "Пока нет друзей. Обменяйтесь кодами.",
                Foreground = Brushes.Gray,
                FontSize = 11,
                TextWrapping = TextWrapping.Wrap
            });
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
            await JoinRoomAsync(roomId, "Звонок: " + friendName, targetId);
        }
        catch (Exception ex)
        {
            StatusText.Text = "Не удалось начать звонок: " + ex.Message;
        }
    }

    private sealed record FriendContact(string Id, string Name, string? ProfileName = null, byte[]? AvatarBytes = null);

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
            if (count > 0 && !_microphoneEnabled)
                MicrophoneButton_Click(this, new RoutedEventArgs());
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
            ClearScreenShareStreams();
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
                else
                {
                    try { if (_webrtc != null) await _webrtc.StopMicrophoneAsync(); }
                    finally { _voiceChat?.StopMicrophone(); }
                }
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


    private static bool LoadNoiseSuppressionSetting()
    {
        try { return !File.Exists(NoiseSuppressionFilePath) || File.ReadAllText(NoiseSuppressionFilePath).Trim() != "false"; }
        catch { return true; }
    }

    private void NoiseSuppression_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsInitialized || NoiseSuppressionCheck == null) return;
        var enabled = NoiseSuppressionCheck.IsChecked == true; ApplyNoiseSettings();
        if (_webrtc != null) _webrtc.NoiseSuppressionEnabled = enabled;
        if (_voiceChat != null) _voiceChat.NoiseSuppressionEnabled = enabled;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(NoiseSuppressionFilePath)!);
            File.WriteAllText(NoiseSuppressionFilePath, enabled ? "true" : "false");
        }
        catch { }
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

    private void ScreenShareExpandButton_Click(object sender, RoutedEventArgs e)
    {
        if (_screenShareFullscreenWindow is { IsVisible: true })
        {
            _screenShareFullscreenWindow.Activate();
            return;
        }

        var image = new Image { Stretch = Stretch.Uniform, Source = ScreenShareImage.Source };
        var viewer = new Window
        {
            Title = "KIRI Voice — демонстрация экрана",
            WindowStyle = WindowStyle.None,
            WindowState = WindowState.Maximized,
            Background = Brushes.Black,
            Content = image,
            Topmost = false
        };
        _screenShareFullscreenWindow = viewer;
        _screenShareFullscreenImage = image;
        viewer.KeyDown += (_, args) =>
        {
            if (args.Key == Key.Escape || args.Key == Key.F11) viewer.Close();
        };
        viewer.MouseLeftButtonDown += (_, args) =>
        {
            if (args.ClickCount == 2) viewer.Close();
        };
        viewer.Closed += (_, _) =>
        {
            _screenShareFullscreenWindow = null;
            _screenShareFullscreenImage = null;
        };
        viewer.Show();
        viewer.Activate();
    }
    private void ShowScreenFrame(string participantId, byte[] frame)
    {
        try
        {
            if (frame == null || frame.Length == 0) return;
            using var stream = new MemoryStream(frame);
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.StreamSource = stream;
            bitmap.EndInit();
            bitmap.Freeze();

            var isNewStream = !_screenStreams.TryGetValue(participantId, out var state);
            if (isNewStream)
            {
                state = new ScreenStreamState { Frame = bitmap, LastFrameUtc = DateTime.UtcNow };
                _screenStreams[participantId] = state;
                if (string.IsNullOrEmpty(_selectedScreenParticipantId) ||
                    !_screenStreams.ContainsKey(_selectedScreenParticipantId))
                    _selectedScreenParticipantId = participantId;
            }
            else
            {
                state!.Frame = bitmap;
                state.LastFrameUtc = DateTime.UtcNow;
            }

            if (_screenShareFullscreenImage != null)
                _screenShareFullscreenImage.Source = bitmap;

            if (isNewStream)
            {
                RefreshScreenShareStreams();
                RefreshParticipants();
            }
            else if (_selectedScreenParticipantId.Equals(participantId, StringComparison.OrdinalIgnoreCase))
                ScreenShareImage.Source = bitmap;
        }
        catch (Exception ex) { StatusText.Text = "Не удалось показать экран: " + ex.Message; }
    }

    private void RefreshScreenShareStreams()
    {
        var activeIds = _screenStreams.Keys
            .OrderBy(GetParticipantDisplayName, StringComparer.CurrentCultureIgnoreCase)
            .ToList();

        if (activeIds.Count == 0)
        {
            _selectedScreenParticipantId = "";
            ScreenShareViewerPanel.Visibility = Visibility.Collapsed;
            ScreenShareImage.Source = null;
            _screenShareFullscreenWindow?.Close();
            ScreenShareSwitchPanel.Visibility = Visibility.Collapsed;
            Grid.SetColumn(ParticipantsScrollViewer, 0);
            Grid.SetColumnSpan(ParticipantsScrollViewer, 2);
            ParticipantsScrollViewer.Width = double.NaN;
            ParticipantsScrollViewer.HorizontalAlignment = HorizontalAlignment.Stretch;
            ParticipantsCenterPanel.Orientation = Orientation.Horizontal;
            VoiceChatPanel.Height = 270;
            return;
        }

        if (!activeIds.Contains(_selectedScreenParticipantId, StringComparer.OrdinalIgnoreCase))
            _selectedScreenParticipantId = activeIds[0];

        ScreenShareViewerPanel.Visibility = Visibility.Visible;
        ScreenShareSwitchPanel.Visibility = activeIds.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        Grid.SetColumn(ParticipantsScrollViewer, 1);
        Grid.SetColumnSpan(ParticipantsScrollViewer, 1);
        ParticipantsScrollViewer.Width = 220;
        ParticipantsScrollViewer.HorizontalAlignment = HorizontalAlignment.Center;
        ParticipantsCenterPanel.Orientation = Orientation.Vertical;
        VoiceChatPanel.Height = 470;
        UpdateSelectedScreenShareDisplay();
    }

    private void PreviousScreenShareButton_Click(object sender, RoutedEventArgs e) => SwitchScreenShare(-1);

    private void NextScreenShareButton_Click(object sender, RoutedEventArgs e) => SwitchScreenShare(1);

    private void SwitchScreenShare(int direction)
    {
        var activeIds = _screenStreams.Keys
            .OrderBy(GetParticipantDisplayName, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
        if (activeIds.Count < 2) return;

        var currentIndex = activeIds.FindIndex(id =>
            string.Equals(id, _selectedScreenParticipantId, StringComparison.OrdinalIgnoreCase));
        if (currentIndex < 0) currentIndex = 0;
        var nextIndex = (currentIndex + direction + activeIds.Count) % activeIds.Count;
        _selectedScreenParticipantId = activeIds[nextIndex];
        UpdateSelectedScreenShareDisplay();
    }

    private void UpdateSelectedScreenShareDisplay()
    {
        if (!_screenStreams.TryGetValue(_selectedScreenParticipantId, out var stream))
            return;

        var participantId = _selectedScreenParticipantId;
        var displayName = GetParticipantDisplayName(participantId);
        ScreenShareTitleText.Text = "Экран: " + displayName;
        ScreenShareImage.Source = stream.Frame;
        if (_screenShareFullscreenImage != null)
            _screenShareFullscreenImage.Source = stream.Frame;
        var activeIds = _screenStreams.Keys
            .OrderBy(GetParticipantDisplayName, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
        var selectedIndex = activeIds.FindIndex(id => string.Equals(id, participantId, StringComparison.OrdinalIgnoreCase));
        ScreenShareStreamCountText.Text = $"{Math.Max(0, selectedIndex) + 1}/{activeIds.Count}";

        var isLocalStream = participantId.Equals(_friendCode, StringComparison.OrdinalIgnoreCase);
        ScreenShareVolumeSlider.IsEnabled = !isLocalStream && _webrtc != null;
        ScreenShareVolumeSlider.Value = isLocalStream ? 100 : _webrtc?.GetRemoteSystemAudioVolume(participantId) ?? 100;
        ScreenShareVolumeLabel.Text = "Звук демонстрации: " + (int)Math.Round(ScreenShareVolumeSlider.Value) + "%";
    }

    private void ScreenShareVolumeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (string.IsNullOrEmpty(_selectedScreenParticipantId) ||
            _selectedScreenParticipantId.Equals(_friendCode, StringComparison.OrdinalIgnoreCase))
            return;

        var value = (int)Math.Round(e.NewValue);
        _webrtc?.SetRemoteSystemAudioVolume(_selectedScreenParticipantId, value);
        if (ScreenShareVolumeLabel != null)
            ScreenShareVolumeLabel.Text = "Звук демонстрации: " + value + "%";
    }

    private void CleanupInactiveScreenStreams()
    {
        var expired = _screenStreams
            .Where(pair => DateTime.UtcNow - pair.Value.LastFrameUtc > TimeSpan.FromSeconds(3))
            .Select(pair => pair.Key)
            .ToArray();
        if (expired.Length == 0) return;
        foreach (var participantId in expired)
            _screenStreams.Remove(participantId);
        RefreshScreenShareStreams();
        RefreshParticipants();
    }

    private void RemoveScreenStream(string participantId)
    {
        if (!_screenStreams.Remove(participantId)) return;
        if (_selectedScreenParticipantId.Equals(participantId, StringComparison.OrdinalIgnoreCase))
            _selectedScreenParticipantId = "";
        RefreshScreenShareStreams();
        RefreshParticipants();
    }

    private void ClearScreenShareStreams()
    {
        _screenStreams.Clear();
        _selectedScreenParticipantId = "";
        RefreshScreenShareStreams();
        RefreshParticipants();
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
        _selectedScreenParticipantId = _friendCode;
        var lastRelayFrameUtc = DateTime.MinValue;
        _screenShareTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(180) };
        _screenShareTimer.Tick += (_, _) =>
        {
            try
            {
                var bytes = ScreenCaptureService.CaptureJpeg(_screenShareSource);
                ShowScreenFrame(_friendCode, bytes);
                _webrtc?.SendScreenFrame(bytes);
                if (_webrtc?.NeedsScreenRelay == true &&
                    DateTime.UtcNow - lastRelayFrameUtc >= TimeSpan.FromMilliseconds(450))
                {
                    lastRelayFrameUtc = DateTime.UtcNow;
                    _ = SendMediaRelayPacketAsync(2, bytes);
                }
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
        RemoveScreenStream(_friendCode);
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
            Title = "Настройки KIRI Voice", Width = 600, Height = 500,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Owner = this,
            ResizeMode = ResizeMode.NoResize,
            Background = new SolidColorBrush(Color.FromRgb(30, 32, 39)), Foreground = Brushes.White
        };
        var settingsResources = (ResourceDictionary)System.Windows.Markup.XamlReader.Parse("""
<ResourceDictionary xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">
    <Style TargetType="TabControl">
        <Setter Property="Background" Value="#25272E"/>
        <Setter Property="Foreground" Value="#F2F3F5"/>
        <Setter Property="BorderThickness" Value="0"/>
        <Setter Property="Template">
            <Setter.Value><ControlTemplate TargetType="TabControl">
                <Grid><Grid.RowDefinitions><RowDefinition Height="Auto"/><RowDefinition Height="*"/></Grid.RowDefinitions>
                    <TabPanel IsItemsHost="True" Margin="0,0,0,8"/>
                    <Border Grid.Row="1" Background="#25272E" CornerRadius="12" Padding="4">
                        <ContentPresenter x:Name="PART_SelectedContentHost" ContentSource="SelectedContent"/>
                    </Border>
                </Grid>
            </ControlTemplate></Setter.Value>
        </Setter>
    </Style>
    <Style TargetType="TabItem">
        <Setter Property="Foreground" Value="#B5BAC1"/>
        <Setter Property="Template"><Setter.Value><ControlTemplate TargetType="TabItem">
            <Border x:Name="Surface" Background="Transparent" CornerRadius="8" Padding="16,10" Margin="0,0,4,0">
                <ContentPresenter ContentSource="Header" HorizontalAlignment="Center" VerticalAlignment="Center"/>
            </Border>
            <ControlTemplate.Triggers>
                <Trigger Property="IsMouseOver" Value="True"><Setter TargetName="Surface" Property="Background" Value="#353842"/></Trigger>
                <Trigger Property="IsSelected" Value="True"><Setter TargetName="Surface" Property="Background" Value="#414550"/><Setter Property="Foreground" Value="White"/></Trigger>
            </ControlTemplate.Triggers>
        </ControlTemplate></Setter.Value></Setter>
    </Style>
    <Style TargetType="Button">
        <Setter Property="Background" Value="#363943"/>
        <Setter Property="Foreground" Value="#F2F3F5"/>
        <Setter Property="BorderThickness" Value="0"/>
        <Setter Property="Cursor" Value="Hand"/>
        <Setter Property="Template"><Setter.Value><ControlTemplate TargetType="Button">
            <Border x:Name="Surface" Background="{TemplateBinding Background}" CornerRadius="8" Padding="{TemplateBinding Padding}">
                <ContentPresenter HorizontalAlignment="Center" VerticalAlignment="Center"/>
            </Border>
            <ControlTemplate.Triggers>
                <Trigger Property="IsMouseOver" Value="True"><Setter TargetName="Surface" Property="Opacity" Value="0.8"/></Trigger>
                <Trigger Property="IsEnabled" Value="False"><Setter TargetName="Surface" Property="Opacity" Value="0.45"/></Trigger>
            </ControlTemplate.Triggers>
        </ControlTemplate></Setter.Value></Setter>
    </Style>
    <Style TargetType="ComboBox">
        <Setter Property="Background" Value="#171A21"/>
        <Setter Property="Foreground" Value="#F2F3F5"/>
        <Setter Property="Template"><Setter.Value><ControlTemplate TargetType="ComboBox">
            <Grid>
                <ToggleButton Focusable="False" IsChecked="{Binding IsDropDownOpen, RelativeSource={RelativeSource TemplatedParent}, Mode=TwoWay}">
                    <ToggleButton.Template><ControlTemplate TargetType="ToggleButton"><Border Background="#171A21" BorderBrush="#414550" BorderThickness="1" CornerRadius="6"/></ControlTemplate></ToggleButton.Template>
                </ToggleButton>
                <ContentPresenter IsHitTestVisible="False" Margin="10,8,30,8" Content="{TemplateBinding SelectionBoxItem}" ContentTemplate="{TemplateBinding SelectionBoxItemTemplate}"/>
                <TextBlock Text="⌄" Foreground="#F2F3F5" HorizontalAlignment="Right" VerticalAlignment="Center" Margin="0,0,10,0" IsHitTestVisible="False"/>
                <Popup x:Name="PART_Popup" Placement="Bottom" IsOpen="{TemplateBinding IsDropDownOpen}" AllowsTransparency="True">
                    <Border Background="#25272E" BorderBrush="#414550" BorderThickness="1" CornerRadius="6" MinWidth="{TemplateBinding ActualWidth}">
                        <ScrollViewer MaxHeight="240"><ItemsPresenter/></ScrollViewer>
                    </Border>
                </Popup>
            </Grid>
        </ControlTemplate></Setter.Value></Setter>
    </Style>
    <Style TargetType="ComboBoxItem">
        <Setter Property="Foreground" Value="#F2F3F5"/>
        <Setter Property="Template"><Setter.Value><ControlTemplate TargetType="ComboBoxItem">
            <Border x:Name="Surface" Background="#25272E" Padding="10,8"><ContentPresenter/></Border>
            <ControlTemplate.Triggers>
                <Trigger Property="IsHighlighted" Value="True"><Setter TargetName="Surface" Property="Background" Value="#414550"/></Trigger>
                <Trigger Property="IsSelected" Value="True"><Setter TargetName="Surface" Property="Background" Value="#363943"/></Trigger>
            </ControlTemplate.Triggers>
        </ControlTemplate></Setter.Value></Setter>
    </Style>
</ResourceDictionary>
""");
        dialog.Resources.MergedDictionaries.Add(settingsResources);
        var tabs = new TabControl { Margin = new Thickness(14) };

        var profilePanel = new StackPanel { Margin = new Thickness(16) };
        profilePanel.Children.Add(new TextBlock { Text = "Имя пользователя", Foreground = Brushes.LightGray, Margin = new Thickness(0, 0, 0, 8) });
        var nameBox = new TextBox
        {
            Text = _profileName,
            Padding = new Thickness(9),
            Background = new SolidColorBrush(Color.FromRgb(23, 26, 33)),
            Foreground = Brushes.White,
            Language = System.Windows.Markup.XmlLanguage.GetLanguage("ru-RU")
        };
        profilePanel.Children.Add(nameBox);
        profilePanel.Children.Add(new TextBlock
        {
            Text = "Можно использовать русские и английские буквы, цифры и пробелы.",
            Foreground = Brushes.Gray,
            FontSize = 10,
            Margin = new Thickness(0, 5, 0, 0)
        });
        byte[]? pendingAvatarBytes = _myAvatarBytes;
        var avatarButton = new Button { Content = pendingAvatarBytes == null ? "Выбрать аватарку…" : "Изменить аватарку…",
            Padding = new Thickness(10, 7, 10, 7), Margin = new Thickness(0, 14, 0, 0), HorizontalAlignment = HorizontalAlignment.Left };
        var avatarPreview = new Image { Width = 84, Height = 84, Stretch = Stretch.UniformToFill, Margin = new Thickness(0, 12, 0, 0), Clip = new EllipseGeometry(new Point(42, 42), 42, 42) };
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
        soundPanel.Children.Add(new TextBlock { Text = "УСТРОЙСТВО ВВОДА", FontSize = 10, FontWeight = FontWeights.Bold, Foreground = Brushes.LightGray, Margin = new Thickness(0, 0, 0, 8) });
        var devices = new ComboBox { Padding = new Thickness(8), MinWidth = 390 };
        devices.Items.Add(new ComboBoxItem { Content = "Устройство по умолчанию Windows", Tag = -1 });
        for (var i = 0; i < WaveIn.DeviceCount; i++)
            devices.Items.Add(new ComboBoxItem { Content = WaveIn.GetCapabilities(i).ProductName, Tag = i });
        var selected = Enumerable.Range(0, devices.Items.Count)
            .FirstOrDefault(i => devices.Items[i] is ComboBoxItem item && item.Tag is int index && index == _selectedInputDeviceIndex);
        devices.SelectedIndex = selected;
        soundPanel.Children.Add(devices);
        soundPanel.Children.Add(new TextBlock { Text = "Выбранное устройство будет использоваться в следующих звонках.", Foreground = Brushes.LightGray, FontSize = 11, Margin = new Thickness(0, 6, 0, 0) });

        soundPanel.Children.Add(new TextBlock { Text = "ПРОВЕРКА МИКРОФОНА", FontSize = 10, FontWeight = FontWeights.Bold, Foreground = Brushes.LightGray, Margin = new Thickness(0, 22, 0, 8) });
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

        var pendingHotkeys = _hotkeySettings.Clone();
        var hotkeysPanel = new StackPanel { Margin = new Thickness(16) };
        hotkeysPanel.Children.Add(new TextBlock
        {
            Text = "Глобальные горячие клавиши работают, даже когда KIRI Voice свёрнут или находится за другим окном.",
            Foreground = Brushes.LightGray, FontSize = 11, TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 16)
        });

        var hotkeyLabels = new Dictionary<string, TextBlock>();
        var hotkeyEditButtons = new Dictionary<string, Button>();
        string? capturingAction = null;
        var captureStatus = new TextBlock
        {
            Text = "Нажми «Изменить», затем введи новую комбинацию клавиш.",
            Foreground = Brushes.LightGray, FontSize = 11, TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 6, 0, 0)
        };

        void AddHotkeyRow(string action, string title)
        {
            var row = new Grid { Margin = new Thickness(0, 0, 0, 10) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var actionText = new TextBlock
            {
                Text = title, Foreground = Brushes.White, FontSize = 13,
                FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(actionText, 0);
            row.Children.Add(actionText);

            var keyText = new TextBlock
            {
                Text = FormatHotkey(GetHotkey(pendingHotkeys, action)),
                Foreground = Brushes.White, FontSize = 12, FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center
            };
            hotkeyLabels[action] = keyText;
            var keyBadge = new Border
            {
                Background = new SolidColorBrush(Color.FromRgb(23, 26, 33)),
                BorderBrush = new SolidColorBrush(Color.FromRgb(65, 69, 80)),
                BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6),
                Padding = new Thickness(10, 7, 10, 7), Margin = new Thickness(10, 0, 8, 0),
                Child = keyText
            };
            Grid.SetColumn(keyBadge, 1);
            row.Children.Add(keyBadge);

            var editButton = new Button
            {
                Content = "Изменить", Padding = new Thickness(12, 7, 12, 7),
                MinWidth = 94, VerticalAlignment = VerticalAlignment.Center
            };
            hotkeyEditButtons[action] = editButton;
            editButton.Click += (_, _) =>
            {
                if (capturingAction != null && hotkeyEditButtons.TryGetValue(capturingAction, out var previousButton))
                    previousButton.Content = "Изменить";
                capturingAction = action;
                editButton.Content = "Нажми клавиши…";
                captureStatus.Text = $"Нажми новую комбинацию для действия «{title}». Esc — отмена.";
                dialog.Activate();
                Keyboard.Focus(editButton);
            };
            Grid.SetColumn(editButton, 2);
            row.Children.Add(editButton);

            hotkeysPanel.Children.Add(new Border
            {
                Background = new SolidColorBrush(Color.FromRgb(32, 34, 42)),
                BorderBrush = new SolidColorBrush(Color.FromRgb(58, 61, 71)),
                BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8),
                Padding = new Thickness(12), Child = row
            });
        }

        AddHotkeyRow("Microphone", "Микрофон — вкл. / выкл.");
        AddHotkeyRow("Deafen", "Наушники — отключить / включить звук");
        AddHotkeyRow("ScreenShare", "Демонстрация экрана — начать / остановить");
        hotkeysPanel.Children.Add(captureStatus);
        tabs.Items.Add(new TabItem { Header = "Горячие клавиши", Content = hotkeysPanel });

        dialog.PreviewKeyDown += (_, args) =>
        {
            if (capturingAction == null) return;

            var pressedKey = args.Key == Key.System ? args.SystemKey : args.Key;
            if (pressedKey == Key.Escape)
            {
                hotkeyEditButtons[capturingAction].Content = "Изменить";
                captureStatus.Text = "Изменение комбинации отменено.";
                capturingAction = null;
                args.Handled = true;
                return;
            }

            if (IsModifierKey(pressedKey))
            {
                args.Handled = true;
                return;
            }

            var modifiers = GetHotkeyModifiers(Keyboard.Modifiers);
            if ((modifiers & (HotkeyModControl | HotkeyModShift | HotkeyModAlt | HotkeyModWindows)) == 0)
            {
                captureStatus.Text = "Добавь к клавише хотя бы один модификатор: Ctrl, Shift, Alt или Win.";
                args.Handled = true;
                return;
            }

            var virtualKey = KeyInterop.VirtualKeyFromKey(pressedKey);
            if (virtualKey <= 0)
            {
                captureStatus.Text = "Не удалось распознать клавишу. Попробуй другую комбинацию.";
                args.Handled = true;
                return;
            }

            var gesture = new HotkeyGesture(modifiers, (uint)virtualKey);
            var duplicateAction = new[] { "Microphone", "Deafen", "ScreenShare" }
                .FirstOrDefault(action => action != capturingAction &&
                    GetHotkey(pendingHotkeys, action).Modifiers == gesture.Modifiers &&
                    GetHotkey(pendingHotkeys, action).VirtualKey == gesture.VirtualKey);
            if (duplicateAction != null)
            {
                captureStatus.Text = $"Комбинация уже назначена: «{GetHotkeyActionName(duplicateAction)}». Выбери другую.";
                args.Handled = true;
                return;
            }

            var actionToUpdate = capturingAction;
            SetHotkey(pendingHotkeys, actionToUpdate, gesture);
            hotkeyLabels[actionToUpdate].Text = FormatHotkey(gesture);
            hotkeyEditButtons[actionToUpdate].Content = "Изменить";
            captureStatus.Text = $"Для действия «{GetHotkeyActionName(actionToUpdate)}» назначено: {FormatHotkey(gesture)}.";
            capturingAction = null;
            args.Handled = true;
        };
        tabs.Items.Add(CreateStorageTab());
        var root = new DockPanel();

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(14, 0, 14, 14) };
        var save = new Button { Content = "Сохранить", Background = new SolidColorBrush(Color.FromRgb(88, 101, 242)), Padding = new Thickness(18, 10, 18, 10), IsDefault = true };
        var cancel = new Button { Content = "Отмена", Padding = new Thickness(14, 7, 14, 7), Margin = new Thickness(8, 0, 0, 0), IsCancel = true };
        save.Click += (_, _) =>
        {
            var value = nameBox.Text.Trim().Normalize(NormalizationForm.FormC);
            if (string.IsNullOrWhiteSpace(value) || value.Length > 32 ||
                value.Any(c => char.IsControl(c) || c == '|'))
            {
                MessageBox.Show(dialog, "Никнейм должен содержать от 1 до 32 символов. Русские буквы поддерживаются.", "Профиль", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            if (!HotkeySettingsAreUnique(pendingHotkeys))
            {
                MessageBox.Show(dialog, "У каждой функции должна быть своя уникальная комбинация клавиш.", "Горячие клавиши",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            if (!TryRegisterHotkeys(pendingHotkeys, out var hotkeyError))
            {
                MessageBox.Show(dialog, hotkeyError, "Горячие клавиши", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            UnregisterGlobalHotkeys();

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
                SaveHotkeySettings(pendingHotkeys);
            }
            catch (Exception ex) { MessageBox.Show(dialog, ex.Message, "Настройки"); return; }
            _hotkeySettings = pendingHotkeys.Clone();
            _profileName = value;
            _myAvatarBytes = pendingAvatarBytes;
            ProfileAvatarImage.Source = _myAvatarBytes == null ? null : CreateAvatarImage(_myAvatarBytes);
            _participantAvatarBytes[_friendCode] = _myAvatarBytes ?? Array.Empty<byte>();
            if (_presenceSocket?.State == WebSocketState.Open)
                _ = SendPresenceTextAsync("PROFILE|" + _profileName.Replace("|", ""));
            if (_relaySocket?.State == WebSocketState.Open)
            {
                _ = SendRoomTextAsync("PROFILE|" + _profileName.Replace("|", ""));
                _ = SendRoomTextAsync("AVATAR|" + _friendCode + "|" +
                    (_myAvatarBytes is { Length: > 0 } ? Convert.ToBase64String(_myAvatarBytes) : ""));
            }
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
        root.Children.Add(tabs);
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
        UnregisterGlobalHotkeys();
        try
        {
            dialog.ShowDialog();
        }
        finally
        {
            ApplyGlobalHotkeys();
        }
    }

    private static byte[]? LoadAvatarBytes()
    {
        try
        {
            if (!File.Exists(AvatarFilePath)) return null;
            var bytes = File.ReadAllBytes(AvatarFilePath);
            if (bytes.Length <= 44 * 1024) return bytes;

            // Keep the encoded WebSocket frame below the 60 KiB limit used by
            // already-deployed relay instances.
            var compressed = PrepareAvatarBytes(AvatarFilePath);
            File.WriteAllBytes(AvatarFilePath, compressed);
            return compressed;
        }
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
            if (output.Length <= 44 * 1024) return output.ToArray();
        }
        throw new InvalidOperationException("Изображение слишком большое после сжатия. Выбери другое.");
    }

    private void ShowParticipantVolumeDialog(string participantId)
    {
        if (_webrtc == null && _voiceChat == null) return;
        var name = GetParticipantDisplayName(participantId);
        var initialVolume = _webrtc?.GetRemoteVolume(participantId) ?? _voiceChat?.GetRemoteVolume(participantId) ?? 100;
        var dialog = new Window
        {
            Title = "Громкость участника", Width = 390, Height = 205,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Owner = this,
            ResizeMode = ResizeMode.NoResize, Background = new SolidColorBrush(Color.FromRgb(30, 32, 39)),
            Foreground = Brushes.White
        };
        var panel = new StackPanel { Margin = new Thickness(20) };
        panel.Children.Add(new TextBlock { Text = name, FontSize = 16, FontWeight = FontWeights.SemiBold });
        var valueText = new TextBlock { Text = initialVolume + "%", Foreground = Brushes.LightGray, Margin = new Thickness(0, 12, 0, 4) };
        var slider = new Slider { Minimum = 0, Maximum = 300, TickFrequency = 25, IsSnapToTickEnabled = false,
            Value = initialVolume, Width = 330 };
        slider.ValueChanged += (_, _) =>
        {
            var value = (int)Math.Round(slider.Value);
            _webrtc?.SetRemoteVolume(participantId, value);
            _voiceChat?.SetRemoteVolume(participantId, value);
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
            var displayName = GetParticipantDisplayName(participant);
            var speaking = _speakingParticipants.Contains(participant);
            var sharingScreen = _screenStreams.ContainsKey(participant);
            ParticipantsSidePanel.Children.Add(new TextBlock { Text = (speaking ? "●  " : "○  ") + displayName + (sharingScreen ? "  ·  📺" : ""),
                Foreground = sharingScreen ? Brushes.LightSkyBlue : speaking ? Brushes.LimeGreen : participant == _friendCode ? Brushes.LightGreen : Brushes.WhiteSmoke,
                FontSize = 11, Margin = new Thickness(0, 2, 0, 2) });
            var card = new Border { Background = new SolidColorBrush(Color.FromRgb(43, 48, 62)),
                CornerRadius = new CornerRadius(12), Padding = new Thickness(16), Margin = new Thickness(8), Width = 140 };
            var stack = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center };

            UIElement avatarContent;
            if (_participantAvatarBytes.TryGetValue(participant, out var avatarData) && avatarData.Length > 0)
            {
                avatarContent = new Image
                {
                    Source = CreateAvatarImage(avatarData),
                    Width = 60,
                    Height = 60,
                    Stretch = Stretch.UniformToFill,
                    Clip = new EllipseGeometry(new Rect(0, 0, 60, 60))
                };
            }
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
            stack.Children.Add(new TextBlock { Text = sharingScreen ? "Демонстрирует экран" :
                    participant == _friendCode ? (speaking ? "Вы говорите" : "Вы") : (speaking ? "Говорит" : "В комнате"),
                Foreground = sharingScreen ? Brushes.LightSkyBlue : speaking ? Brushes.LimeGreen : Brushes.LightGreen,
                FontSize = 10, HorizontalAlignment = HorizontalAlignment.Center });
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

    private void AddChatMessage(string sender, string message) =>
        AddRoomChatMessage(sender, message);

    protected override void OnClosed(EventArgs e)
    {
        UnregisterGlobalHotkeys();
        _hotkeySource?.RemoveHook(HotkeyWindowProc);
        _hotkeySource = null;
        DisconnectButton_Click(this, new RoutedEventArgs());
        _screenStreamCleanupTimer?.Stop();
        _screenStreamCleanupTimer = null;
        try { _presenceSocket?.Abort(); } catch { }
        _presenceSocket?.Dispose();
        _presenceSocket = null;
        base.OnClosed(e);
    }
}