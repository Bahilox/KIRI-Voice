using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Sockets;
using NAudio.Wave;

namespace KiriVoice;

// Local-network voice transport. The Render WebSocket relay remains a separate mode.
public sealed class LocalLanVoiceService : IAsyncDisposable
{
    private sealed class Peer
    {
        public required TcpClient Client { get; init; }
        public required NetworkStream Stream { get; init; }
        public SemaphoreSlim SendLock { get; } = new(1, 1);
    }

    private readonly TcpListener? _listener;
    private readonly TcpClient? _upstream;
    private readonly ConcurrentDictionary<TcpClient, Peer> _peers = new();
    private readonly WaveIn _input;
    private readonly WaveOut _output;
    private readonly BufferedWaveProvider _playback;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task? _acceptTask;
    private readonly Task? _receiveTask;
    private bool _disposed;
    private volatile bool _deafened;

    public event Action<int>? PeerCountChanged;
    public int ConnectedPeerCount => _upstream != null ? 1 : _peers.Count;

    private LocalLanVoiceService(TcpListener? listener, TcpClient? upstream, int audioInputDeviceIndex)
    {
        _listener = listener;
        _upstream = upstream;
        var format = new WaveFormat(48000, 16, 1);
        _playback = new BufferedWaveProvider(format, TimeSpan.FromSeconds(2))
        {
            DiscardOnBufferOverflow = true,
            ReadFully = true
        };
        _output = new WaveOut { BufferMilliseconds = 40, NumberOfBuffers = 3 };
        _output.Init(_playback);
        _output.Play();
        _input = new WaveIn { DeviceNumber = audioInputDeviceIndex, WaveFormat = format, BufferMilliseconds = 20, NumberOfBuffers = 3 };
        _input.DataAvailable += OnAudioCaptured;

        if (_listener != null)
            _acceptTask = AcceptLoopAsync(_cts.Token);
        if (_upstream != null)
            _receiveTask = ReceiveLoopAsync(_upstream, _cts.Token);
    }

    public static Task<LocalLanVoiceService> StartHostAsync(int port, int audioInputDeviceIndex = -1)
    {
        var listener = new TcpListener(IPAddress.Any, port);
        listener.Start();
        return Task.FromResult(new LocalLanVoiceService(listener, null, audioInputDeviceIndex));
    }

    public static async Task<LocalLanVoiceService> JoinAsync(string host, int port, int audioInputDeviceIndex = -1)
    {
        var client = new TcpClient();
        await client.ConnectAsync(host, port);
        return new LocalLanVoiceService(null, client, audioInputDeviceIndex);
    }

    public void SetDeafened(bool deafened)
    {
        _deafened = deafened;
        if (deafened)
            _playback.ClearBuffer();
    }

    public void StartMicrophone() => _input.StartRecording();

    public void StopMicrophone()
    {
        try { _input.StopRecording(); } catch { }
    }

    private void OnAudioCaptured(object? sender, WaveInEventArgs e)
    {
        if (_disposed || e.BytesRecorded <= 0) return;
        var packet = new byte[e.BytesRecorded];
        Buffer.BlockCopy(e.Buffer, 0, packet, 0, e.BytesRecorded);
        _ = SendAudioAsync(packet);
    }

    private async Task SendAudioAsync(byte[] packet)
    {
        try
        {
            if (_upstream != null)
                await WriteFrameAsync(_upstream.GetStream(), packet, _cts.Token);
            else
                await BroadcastAsync(packet, null, _cts.Token);
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException or OperationCanceledException) { }
    }

    private async Task AcceptLoopAsync(CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                var client = await _listener!.AcceptTcpClientAsync(token);
                client.NoDelay = true;
                var peer = new Peer { Client = client, Stream = client.GetStream() };
                _peers[client] = peer;
                PeerCountChanged?.Invoke(_peers.Count);
                _ = HandlePeerAsync(peer, token);
            }
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
    }

    private async Task HandlePeerAsync(Peer peer, CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                var packet = await ReadFrameAsync(peer.Stream, token);
                if (packet == null) break;
                if (!_deafened) _playback.AddSamples(packet, 0, packet.Length);
                await BroadcastAsync(packet, peer.Client, token);
            }
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException or OperationCanceledException) { }
        finally
        {
            _peers.TryRemove(peer.Client, out _);
            PeerCountChanged?.Invoke(_peers.Count);
            peer.Client.Dispose();
            peer.SendLock.Dispose();
        }
    }

    private async Task ReceiveLoopAsync(TcpClient client, CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                var packet = await ReadFrameAsync(client.GetStream(), token);
                if (packet == null) break;
                _playback.AddSamples(packet, 0, packet.Length);
            }
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException or OperationCanceledException) { }
        finally { PeerCountChanged?.Invoke(0); }
    }

    private async Task BroadcastAsync(byte[] packet, TcpClient? excluded, CancellationToken token)
    {
        var peers = _peers.Values.Where(p => p.Client != excluded).ToArray();
        await Task.WhenAll(peers.Select(async peer =>
        {
            await peer.SendLock.WaitAsync(token);
            try { await WriteFrameAsync(peer.Stream, packet, token); }
            catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException or OperationCanceledException) { }
            finally { peer.SendLock.Release(); }
        }));
    }

    private static async Task WriteFrameAsync(NetworkStream stream, byte[] packet, CancellationToken token)
    {
        var header = BitConverter.GetBytes(packet.Length);
        await stream.WriteAsync(header, token);
        await stream.WriteAsync(packet, token);
    }

    private static async Task<byte[]?> ReadFrameAsync(NetworkStream stream, CancellationToken token)
    {
        var header = new byte[4];
        if (!await ReadExactAsync(stream, header, token)) return null;
        var length = BitConverter.ToInt32(header, 0);
        if (length is <= 0 or > 8192) throw new IOException("Invalid audio frame size.");
        var packet = new byte[length];
        if (!await ReadExactAsync(stream, packet, token)) return null;
        return packet;
    }

    private static async Task<bool> ReadExactAsync(NetworkStream stream, byte[] buffer, CancellationToken token)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(offset), token);
            if (read == 0) return false;
            offset += read;
        }
        return true;
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        _input.DataAvailable -= OnAudioCaptured;
        StopMicrophone();
        _input.Dispose();
        _cts.Cancel();
        _listener?.Stop();
        _upstream?.Close();
        foreach (var peer in _peers.Values) peer.Client.Close();
        if (_acceptTask != null) try { await _acceptTask; } catch { }
        if (_receiveTask != null) try { await _receiveTask; } catch { }
        _output.Stop();
        _output.Dispose();
        _cts.Dispose();
    }
}
