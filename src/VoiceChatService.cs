using System.Threading.Channels;
using NAudio.Wave;

namespace KiriVoice;

public sealed class VoiceChatService : IAsyncDisposable
{
    private sealed class RemotePlayback
    {
        public required WaveOut Output { get; init; }
        public required BufferedWaveProvider Buffer { get; init; }
    }

    private readonly Func<byte[], Task> _sendAudio;
    private readonly WaveIn _input;
    private readonly Channel<byte[]> _outgoing;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _senderTask;
    private readonly object _playbackLock = new();
    private readonly Dictionary<string, RemotePlayback> _remotePlayback = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> _remoteVolumes = new(StringComparer.OrdinalIgnoreCase);
    private readonly int _outputDeviceIndex;
    private readonly WaveFormat _format = new(16000, 16, 1);
    private volatile bool _disposed;
    private volatile bool _deafened;
    private bool _recording;
    public bool NoiseSuppressionEnabled { get; set; } = true; public int NoiseStrength { get; set; } = 65;
    private readonly AudioNoiseSuppressor _noiseSuppressor = new();

    public event Action<string>? StatusChanged;
    public event Action<string, bool>? SpeakingChanged;
    private readonly Dictionary<string, (int Voice, int Silence, bool Speaking)> _voiceStates = new(StringComparer.OrdinalIgnoreCase);
    private int _localVoiceFrames;
    private int _localSilenceFrames;
    private bool _localSpeaking;

    public VoiceChatService(Func<byte[], Task> sendAudio, int inputDeviceIndex = -1, int outputDeviceIndex = -1)
    {
        _sendAudio = sendAudio ?? throw new ArgumentNullException(nameof(sendAudio));
        _outputDeviceIndex = outputDeviceIndex;
        _input = new WaveIn
        {
            DeviceNumber = inputDeviceIndex,
            WaveFormat = _format,
            BufferMilliseconds = 20,
            NumberOfBuffers = 3
        };
        _input.DataAvailable += OnAudioCaptured;
        _outgoing = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(16)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false
        });
        _senderTask = SendAudioLoopAsync(_cts.Token);
    }

    private static bool DetectVoice(byte[] audio)
    {
        if (audio.Length < 2 || audio.Length % 2 != 0) return false;
        double sum = 0;
        var count = audio.Length / 2;
        for (var i = 0; i < count; i++)
        {
            var sample = BitConverter.ToInt16(audio, i * 2);
            sum += (double)sample * sample;
        }
        return Math.Sqrt(sum / count) > 420;
    }

    private void UpdateVoiceActivity(string participantId, bool voiceDetected, bool local)
    {
        if (local)
        {
            if (voiceDetected) { _localVoiceFrames++; _localSilenceFrames = 0; }
            else { _localSilenceFrames++; _localVoiceFrames = 0; }
            var next = _localSpeaking ? _localSilenceFrames < 8 : _localVoiceFrames >= 2;
            if (next != _localSpeaking)
            {
                _localSpeaking = next;
                SpeakingChanged?.Invoke(participantId, next);
            }
            return;
        }
        var state = _voiceStates.TryGetValue(participantId, out var current) ? current : (Voice: 0, Silence: 0, Speaking: false);
        var voices = voiceDetected ? state.Voice + 1 : 0;
        var silences = voiceDetected ? 0 : state.Silence + 1;
        var speaking = state.Speaking ? silences < 9 : voices >= 3;
        _voiceStates[participantId] = (voices, silences, speaking);
        if (speaking != state.Speaking) SpeakingChanged?.Invoke(participantId, speaking);
    }
    public void StartMicrophone()
    {
        if (_disposed || _recording) return;
        _input.StartRecording();
        _recording = true;
    }

    public void StopMicrophone()
    {
        if (!_recording) return;
        try { _input.StopRecording(); }
        catch { }
        _recording = false;
    }

    public void SetDeafened(bool deafened)
    {
        _deafened = deafened;
        if (!deafened) return;
        lock (_playbackLock)
            foreach (var playback in _remotePlayback.Values)
                playback.Buffer.ClearBuffer();
    }

    public void SetRemoteVolume(string participantId, int percent)
    {
        lock (_playbackLock)
            _remoteVolumes[participantId] = Math.Clamp(percent, 0, 300);
    }

    public int GetRemoteVolume(string participantId)
    {
        lock (_playbackLock)
            return _remoteVolumes.TryGetValue(participantId, out var value) ? value : 100;
    }

    public void PlayReceivedAudio(string senderId, byte[] audio)
    {
        if (_disposed || _deafened || audio.Length == 0 || audio.Length % 2 != 0)
            return;

        try
        {
            UpdateVoiceActivity(senderId, DetectVoice(audio), false);
            RemotePlayback playback;
            int volume;
            lock (_playbackLock)
            {
                if (!_remotePlayback.TryGetValue(senderId, out playback!))
                {
                    var buffer = new BufferedWaveProvider(_format, TimeSpan.FromSeconds(1))
                    {
                        DiscardOnBufferOverflow = true,
                        ReadFully = true
                    };
                    var output = new WaveOut { DeviceNumber = _outputDeviceIndex, BufferMilliseconds = 40, NumberOfBuffers = 3 };
                    output.Init(buffer);
                    output.Play();
                    playback = new RemotePlayback { Output = output, Buffer = buffer };
                    _remotePlayback[senderId] = playback;
                }
                volume = _remoteVolumes.TryGetValue(senderId, out var savedVolume) ? savedVolume : 100;
            }

            var samples = audio.ToArray();
            if (volume != 100)
            {
                var gain = volume / 100.0;
                for (var offset = 0; offset < samples.Length; offset += 2)
                {
                    var sample = BitConverter.ToInt16(samples, offset);
                    var amplified = (short)Math.Clamp((int)Math.Round(sample * gain), short.MinValue, short.MaxValue);
                    BitConverter.TryWriteBytes(samples.AsSpan(offset, 2), amplified);
                }
            }
            playback.Buffer.AddSamples(samples, 0, samples.Length);
        }
        catch (Exception ex)
        {
            StatusChanged?.Invoke("Не удалось воспроизвести резервный звук: " + ex.Message);
        }
    }

    private void OnAudioCaptured(object? sender, WaveInEventArgs e)
    {
        if (e.BytesRecorded <= 0 || _disposed)
            return;
        var packet = new byte[e.BytesRecorded];
        Buffer.BlockCopy(e.Buffer, 0, packet, 0, e.BytesRecorded);
                if (NoiseSuppressionEnabled)
        {
            var samples = new short[packet.Length / 2];
            Buffer.BlockCopy(packet, 0, samples, 0, packet.Length);
            _noiseSuppressor.Process(samples, NoiseStrength);
            Buffer.BlockCopy(samples, 0, packet, 0, packet.Length);
        }UpdateVoiceActivity("", DetectVoice(packet), true);
        _outgoing.Writer.TryWrite(packet);
    }

    private async Task SendAudioLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            await foreach (var packet in _outgoing.Reader.ReadAllAsync(cancellationToken))
            {
                if (_disposed) break;
                try { await _sendAudio(packet); }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { break; }
                catch (Exception ex) { StatusChanged?.Invoke("Резервная передача звука: " + ex.Message); }
            }
        }
        catch (OperationCanceledException) { }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        _input.DataAvailable -= OnAudioCaptured;
        try { _input.StopRecording(); } catch { }
        _recording = false;
        _input.Dispose();
        _outgoing.Writer.TryComplete();
        _cts.Cancel();
        try { await _senderTask; } catch { }
        lock (_playbackLock)
        {
            foreach (var playback in _remotePlayback.Values)
            {
                try { playback.Output.Stop(); } catch { }
                playback.Output.Dispose();
            }
            _remotePlayback.Clear();
            _remoteVolumes.Clear();
        }
        _cts.Dispose();
    }
}