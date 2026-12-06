using System.Net.WebSockets;
using System.Threading.Channels;
using NAudio.Wave;

namespace KiriVoice;

public sealed class VoiceChatService : IAsyncDisposable
{
    private readonly ClientWebSocket _socket;
    private readonly WaveIn _input;
    private readonly WaveOut _output;
    private readonly BufferedWaveProvider _playback;
    private readonly Channel<byte[]> _outgoing;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _senderTask;
    private bool _disposed;
    private volatile bool _deafened;

    public VoiceChatService(ClientWebSocket socket)
    {
        _socket = socket;
        var format = new WaveFormat(48000, 16, 1);

        _playback = new BufferedWaveProvider(format, TimeSpan.FromSeconds(2))
        {
            DiscardOnBufferOverflow = true,
            ReadFully = true
        };

        _output = new WaveOut { BufferMilliseconds = 35, NumberOfBuffers = 3 };
        _output.Init(_playback);
        _output.Play();

        _outgoing = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(12)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false
        });

        _input = new WaveIn
        {
            WaveFormat = format,
            BufferMilliseconds = 20,
            NumberOfBuffers = 3
        };
        _input.DataAvailable += OnAudioCaptured;
        _senderTask = SendAudioLoopAsync(_cts.Token);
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
        if (e.BytesRecorded <= 0 || _disposed)
            return;

        var packet = new byte[e.BytesRecorded];
        Buffer.BlockCopy(e.Buffer, 0, packet, 0, e.BytesRecorded);
        _outgoing.Writer.TryWrite(packet);
    }

    private async Task SendAudioLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            await foreach (var packet in _outgoing.Reader.ReadAllAsync(cancellationToken))
            {
                if (_socket.State != WebSocketState.Open)
                    break;

                await _socket.SendAsync(
                    packet,
                    WebSocketMessageType.Binary,
                    true,
                    cancellationToken);
            }
        }
        catch (OperationCanceledException) { }
        catch (WebSocketException) { }
    }

    public void PlayReceivedAudio(byte[] audio)
    {
        if (!_disposed && !_deafened && audio.Length > 0)
            _playback.AddSamples(audio, 0, audio.Length);
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;

        _input.DataAvailable -= OnAudioCaptured;
        try { _input.StopRecording(); } catch { }
        _input.Dispose();

        _outgoing.Writer.TryComplete();
        _cts.Cancel();
        try { await _senderTask; } catch { }

        _output.Stop();
        _output.Dispose();
        _cts.Dispose();
    }
}