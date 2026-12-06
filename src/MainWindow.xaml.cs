using System.IO;
using System.Net;
using System.Net.Sockets;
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
    private bool _microphoneEnabled;

    public MainWindow()
    {
        InitializeComponent();
    }

    private async void ListenButton_Click(object sender, RoutedEventArgs e)
    {
        if (_listener != null)
        {
            StatusText.Text = "Ожидание подключений уже запущено.";
            return;
        }

        try
        {
            _serverCts = new CancellationTokenSource();
            _listener = new TcpListener(IPAddress.Any, Port);
            _listener.Start();
            NetworkStatusText.Text = "●  Ожидает подключения";
            NetworkStatusText.Foreground = System.Windows.Media.Brushes.LightGreen;
            CallStatusText.Text = $"Ожидание на порту {Port}";
            StatusText.Text = $"Сервер запущен. Ожидаю подключение на порту {Port}...";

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
            StatusText.Text = $"Ошибка сервера: {ex.Message}";
            StopServer();
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Ошибка: {ex.Message}";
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
                throw new IOException("Не получено имя пользователя.");

            var peerName = hello[6..];
            Dispatcher.Invoke(() =>
            {
                PeerNameText.Text = peerName;
                PeerDetailsText.Text = $"Подключён: {client.Client.RemoteEndPoint}";
                CallStatusText.Text = "Соединение установлено";
                StatusText.Text = $"Пользователь {peerName} подключился!";
                NetworkStatusText.Text = "●  Пользователь подключён";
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
                    PeerDetailsText.Text = "Здесь появится имя подключившегося пользователя.";
                    CallStatusText.Text = "Ожидание соединения";
                    NetworkStatusText.Text = _listener == null ? "●  Не подключён" : "●  Ожидает подключения";
                });
            }
            client.Close();
        }
    }

    private async void ConnectButton_Click(object sender, RoutedEventArgs e)
    {
        if (_client != null)
        {
            StatusText.Text = "Уже есть активное соединение.";
            return;
        }

        var ip = IpAddressBox.Text.Trim();
        var name = UserNameBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            StatusText.Text = "Укажи своё имя.";
            return;
        }

        try
        {
            StatusText.Text = $"Подключаюсь к {ip}:{Port}...";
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
                StatusText.Text = response == "BUSY" ? "Сервер уже занят другим подключением." : "Сервер не подтвердил подключение.";
                return;
            }

            NetworkStatusText.Text = "●  Подключено";
            NetworkStatusText.Foreground = System.Windows.Media.Brushes.LightGreen;
            PeerNameText.Text = "Соединение установлено";
            PeerDetailsText.Text = $"Подключено к {ip}:{Port}";
            CallStatusText.Text = "TCP-соединение активно";
            StatusText.Text = $"Успешно подключились к {ip}.";

            _ = MonitorClientAsync(client, reader);
        }
        catch (Exception ex)
        {
            _client?.Close();
            _client = null;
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
                    NetworkStatusText.Text = "●  Не подключён";
                    PeerNameText.Text = "Пока никто не подключён";
                    PeerDetailsText.Text = "Соединение закрыто.";
                    CallStatusText.Text = "Ожидание соединения";
                    StatusText.Text = "Собеседник отключился.";
                });
            }
            client.Close();
        }
    }

    private void DisconnectButton_Click(object sender, RoutedEventArgs e)
    {
        try { _writer?.WriteLine("BYE"); } catch { }
        _client?.Close();
        _client = null;
        _writer = null;
        StopServer();
        NetworkStatusText.Text = "●  Не подключён";
        NetworkStatusText.Foreground = System.Windows.Media.Brushes.Orange;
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

    private void MicrophoneButton_Click(object sender, RoutedEventArgs e)
    {
        _microphoneEnabled = !_microphoneEnabled;
        StatusText.Text = _microphoneEnabled ? "Микрофон подключим на следующем этапе." : "Микрофон выключен.";
    }

    protected override void OnClosed(EventArgs e)
    {
        DisconnectButton_Click(this, new RoutedEventArgs());
        base.OnClosed(e);
    }
}
