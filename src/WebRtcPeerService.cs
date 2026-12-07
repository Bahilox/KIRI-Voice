using System.IO;
using System.Collections.Concurrent;
using System.Text.Json;
using NAudio.Wave;
using SIPSorcery.Media;
using SIPSorcery.Net;
using SIPSorceryMedia.Windows;
using SIPSorceryMedia.Abstractions;

namespace KiriVoice;

/// <summary>One-to-one WebRTC audio peer. The WebSocket is used only for signaling.</summary>
public sealed class WebRtcPeerService : IAsyncDisposable
{
    private sealed class Peer
    {
        public required RTCPeerConnection Connection { get; init; }
        public required WindowsAudioEndPoint Audio { get; init; }
        public required AudioEncoder Encoder { get; init; }
        public AudioFormat? Format { get; set; }
        public int RemoteVolumePercent { get; set; } = 100;
        public int RemoteSystemAudioVolumePercent { get; set; } = 100;
        public RTCDataChannel? ScreenChannel { get; set; }
        public RTCDataChannel? SystemAudioChannel { get; set; }
        public RTCDataChannel? FileChannel { get; set; }
        public WaveOut? SystemAudioOutput { get; set; }
        public BufferedWaveProvider? SystemAudioBuffer { get; set; }
        public readonly object SystemAudioLock = new();
        public readonly ConcurrentQueue<RTCIceCandidateInit> PendingCandidates = new();
        public bool RemoteDescriptionSet;
        public volatile bool IsConnected;
        public long LastAudioPacketTicks;
    }

    private readonly string _localId;
    private readonly Func<string, string, Task> _sendSignal;
    private volatile bool _microphoneEnabled;
    private volatile bool _deafened;
    public int InputGainPercent { get; set; } = 100;
    public bool NoiseSuppressionEnabled { get; set; } = true; public int NoiseStrength { get; set; } = 65;
    private readonly AudioNoiseSuppressor _noiseSuppressor = new();
    public int OutputVolumePercent { get; set; } = 100;
    public double VoiceActivityThreshold { get; set; } = 420;
    private readonly ConcurrentDictionary<string, Peer> _peers = new();
    private readonly RTCConfiguration _configuration = new()
    {
        iceServers = new List<RTCIceServer>
        {
            new() { urls = "stun:stun.l.google.com:19302" },
            new() { urls = "stun:stun.cloudflare.com:3478" }
        }
    };
    private bool _disposed;
    private WasapiLoopbackCapture? _systemAudioCapture;

    public event Action<string>? StatusChanged;
    public event Action<string, bool>? SpeakingChanged;
    public event Action<string, byte[]>? ScreenFrameReceived;
    public event Action<string, byte[]>? FileDataReceived;
    private readonly int _inputDeviceIndex;
    private readonly int _outputDeviceIndex;
    private readonly Dictionary<string, bool> _speakingStates = new();
    private readonly Dictionary<string, int> _remoteVoiceFrames = new();
    private readonly Dictionary<string, int> _remoteSilenceFrames = new();
    private bool _localSpeaking;
    private int _localVoiceFrames;
    private int _localSilenceFrames;

    public WebRtcPeerService(string localId, Func<string, string, Task> sendSignal, int inputDeviceIndex = -1, int outputDeviceIndex = -1)
    {
        _localId = localId;
        _sendSignal = sendSignal;
        _inputDeviceIndex = inputDeviceIndex;
        _outputDeviceIndex = outputDeviceIndex;
    }

    public async Task CreateOfferAsync(string remoteId)
    {
        var peer = CreatePeer(remoteId);
        var offer = peer.Connection.createOffer(null);
        await peer.Connection.setLocalDescription(offer);
        await _sendSignal(remoteId, offer.toJSON());
        StatusChanged?.Invoke($"WebRTC: отправлено предложение {remoteId}");
    }

    private Peer CreatePeer(string remoteId)
    {
        if (_peers.TryGetValue(remoteId, out var existing)) return existing;

        var pc = new RTCPeerConnection(_configuration);
        // Each peer owns its encoder and capture endpoint to keep codec state isolated.
        var encoder = new AudioEncoder(includeOpus: false);
        var audio = new WindowsAudioEndPoint(encoder, audioOutDeviceIndex: _outputDeviceIndex, audioInDeviceIndex: _inputDeviceIndex);
        var peer = new Peer { Connection = pc, Audio = audio, Encoder = encoder };
        var screenChannelTask = pc.createDataChannel("kiri-screen", new RTCDataChannelInit
        {
            ordered = false,
            maxRetransmits = 0
        });
        peer.ScreenChannel = screenChannelTask.GetAwaiter().GetResult();
        peer.ScreenChannel.onmessage += (_, _, data) => ScreenFrameReceived?.Invoke(remoteId, data);
        var systemAudioChannelTask = pc.createDataChannel("kiri-system-audio", new RTCDataChannelInit
        {
            ordered = false,
            maxRetransmits = 0
        });
        peer.SystemAudioChannel = systemAudioChannelTask.GetAwaiter().GetResult();
        peer.SystemAudioChannel.onmessage += (_, _, data) => ReceiveSystemAudio(peer, data);
        var fileChannelTask = pc.createDataChannel("kiri-files", new RTCDataChannelInit
        {
            ordered = true
        });
        peer.FileChannel = fileChannelTask.GetAwaiter().GetResult();
        AttachFileChannel(remoteId, peer.FileChannel);
        pc.ondatachannel += channel =>
        {
            if (string.Equals(channel.label, "kiri-screen", StringComparison.Ordinal))
                channel.onmessage += (_, _, data) => ScreenFrameReceived?.Invoke(remoteId, data);
            else if (string.Equals(channel.label, "kiri-system-audio", StringComparison.Ordinal))
                channel.onmessage += (_, _, data) => ReceiveSystemAudio(peer, data);
            else if (string.Equals(channel.label, "kiri-files", StringComparison.Ordinal))
                AttachFileChannel(remoteId, channel);
        };
        pc.addTrack(new MediaStreamTrack(audio.GetAudioSourceFormats(), MediaStreamStatusEnum.SendRecv));
        audio.OnAudioSourceEncodedSample += (duration, sample) =>
        {
            var outgoing = sample;
            if (peer.Format != null)
            {
                var pcm = encoder.DecodeAudio(sample, peer.Format.Value);
                                if (NoiseSuppressionEnabled) _noiseSuppressor.Process(pcm, NoiseStrength);
var gain = Math.Clamp(InputGainPercent, 0, 200) / 100.0;
                if (NoiseSuppressionEnabled || Math.Abs(gain - 1.0) > 0.001)
                {
                    for (var i = 0; i < pcm.Length; i++)
                        pcm[i] = (short)Math.Clamp((int)Math.Round(pcm[i] * gain), short.MinValue, short.MaxValue);
                    outgoing = encoder.EncodeAudio(pcm, peer.Format.Value);
                }
                UpdateSpeaking(_localId, MeasureVoice(encoder, outgoing, peer.Format.Value), true);
            }
            pc.SendAudio(duration, outgoing);
        };
        pc.OnAudioFormatsNegotiated += formats =>
        {
            if (formats.Count > 0)
            {
                peer.Format = formats[0];
                audio.SetAudioSourceFormat(formats[0]);
                audio.SetAudioSinkFormat(formats[0]);
            }
        };
        pc.OnRtpPacketReceived += (remote, media, packet) =>
        {
            if (media == SDPMediaTypesEnum.audio)
            {
                if (peer.Format != null)
                {
                    var pcm = encoder.DecodeAudio(packet.Payload, peer.Format.Value);
                    var gain = (peer.RemoteVolumePercent / 100.0) * (OutputVolumePercent / 100.0);
                    var pcmBytes = new byte[pcm.Length * 2];
                    for (var i = 0; i < pcm.Length; i++)
                    {
                        var amplified = (short)Math.Clamp((int)Math.Round(pcm[i] * gain), short.MinValue, short.MaxValue);
                        BitConverter.TryWriteBytes(pcmBytes.AsSpan(i * 2, 2), amplified);
                    }
                    if (!_deafened)
                    {
                        audio.GotAudioSample(pcmBytes);
                        Interlocked.Exchange(ref peer.LastAudioPacketTicks, DateTime.UtcNow.Ticks);
                    }
                    UpdateSpeaking(remoteId, MeasureVoice(encoder, packet.Payload, peer.Format.Value), false);
                }
            }
        };
        pc.onicecandidate += candidate =>
        {
            if (candidate != null)
                _ = _sendSignal(remoteId, candidate.toJSON());
        };
        pc.onconnectionstatechange += async state =>
        {
            peer.IsConnected = state == RTCPeerConnectionState.connected;
            StatusChanged?.Invoke($"WebRTC с {remoteId}: {state}");
            if (state == RTCPeerConnectionState.connected)
                await audio.StartAudioSink();
            else if (state is RTCPeerConnectionState.failed or RTCPeerConnectionState.closed)
                await audio.CloseAudioSink();
        };

        if (!_peers.TryAdd(remoteId, peer))
        {
            pc.Close("duplicate peer");
            audio.Close();
            return _peers[remoteId];
        }
        if (_microphoneEnabled)
            _ = audio.StartAudio();
        return peer;
    }

    public async Task HandleSignalAsync(string remoteId, string json)
    {
        if (json.StartsWith("VAD|", StringComparison.Ordinal))
        {
            SpeakingChanged?.Invoke(remoteId, json.EndsWith("|1", StringComparison.Ordinal));
            return;
        }

        if (RTCSessionDescriptionInit.TryParse(json, out var description))
        {
            var peer = CreatePeer(remoteId);
            var result = peer.Connection.setRemoteDescription(description);
            if (result != SetDescriptionResultEnum.OK)
                throw new InvalidOperationException($"Не удалось принять SDP: {result}");
            peer.RemoteDescriptionSet = true;
            while (peer.PendingCandidates.TryDequeue(out var candidate))
                peer.Connection.addIceCandidate(candidate);

            if (description.type == RTCSdpType.offer)
            {
                var answer = peer.Connection.createAnswer(null);
                await peer.Connection.setLocalDescription(answer);
                await _sendSignal(remoteId, answer.toJSON());
            }
            return;
        }

        if (RTCIceCandidateInit.TryParse(json, out var ice))
        {
            var peer = CreatePeer(remoteId);
            if (peer.RemoteDescriptionSet)
                peer.Connection.addIceCandidate(ice);
            else
                peer.PendingCandidates.Enqueue(ice);
        }
    }



    private bool MeasureVoice(AudioEncoder encoder, byte[] encoded, AudioFormat format)
    {
        try
        {
            var pcm = encoder.DecodeAudio(encoded, format);
            if (pcm.Length == 0) return false;
            double sum = 0;
            foreach (var sample in pcm)
                sum += (double)sample * sample;
            return Math.Sqrt(sum / pcm.Length) > VoiceActivityThreshold;
        }
        catch { return false; }
    }

    private void UpdateSpeaking(string participantId, bool voiceDetected, bool isLocal)
    {
        if (isLocal)
        {
            if (voiceDetected) { _localVoiceFrames++; _localSilenceFrames = 0; }
            else { _localSilenceFrames++; _localVoiceFrames = 0; }
            var next = _localSpeaking ? _localSilenceFrames < 8 : _localVoiceFrames >= 2;
            if (next != _localSpeaking)
            {
                _localSpeaking = next;
                SpeakingChanged?.Invoke(_localId, next);
                foreach (var peerId in _peers.Keys)
                    _ = _sendSignal(peerId, next ? "VAD|1" : "VAD|0");
            }
            return;
        }

        int voices = _remoteVoiceFrames.TryGetValue(participantId, out var v) ? v : 0;
        int silences = _remoteSilenceFrames.TryGetValue(participantId, out var silence) ? silence : 0;
        if (voiceDetected) { voices++; silences = 0; }
        else { silences++; voices = 0; }
        _remoteVoiceFrames[participantId] = voices;
        _remoteSilenceFrames[participantId] = silences;
        var current = _speakingStates.TryGetValue(participantId, out var state) && state;
        var nextRemote = current ? silences < 9 : voices >= 3;
        if (current != nextRemote)
        {
            _speakingStates[participantId] = nextRemote;
            SpeakingChanged?.Invoke(participantId, nextRemote);
        }
    }

    public void SendScreenFrame(byte[] jpegFrame)
    {
        if (jpegFrame == null || jpegFrame.Length == 0 || jpegFrame.Length > 60 * 1024) return;
        foreach (var peer in _peers.Values)
        {
            try
            {
                if (peer.ScreenChannel?.IsOpened == true)
                    peer.ScreenChannel.send(jpegFrame);
            }
            catch { }
        }
    }

    private void AttachFileChannel(string remoteId, RTCDataChannel channel)
    {
        channel.onmessage += (_, _, data) => FileDataReceived?.Invoke(remoteId, data);
    }

    public bool IsFileChannelOpen(string remoteId) =>
        _peers.TryGetValue(remoteId, out var peer) && peer.IsConnected && peer.FileChannel?.IsOpened == true;

    public async Task SendFileDataAsync(string remoteId, byte[] data, CancellationToken cancellationToken = default)
    {
        if (!_peers.TryGetValue(remoteId, out var peer) || peer.FileChannel?.IsOpened != true)
            throw new IOException("Прямой канал передачи файлов с участником не открыт.");
        var channel = peer.FileChannel;
        while (channel.bufferedAmount > 1024 * 1024)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await Task.Delay(10, cancellationToken);
            if (!channel.IsOpened) throw new IOException("Прямое соединение прервано.");
        }
        if (!channel.IsOpened) throw new IOException("Прямое соединение прервано.");
        channel.send(data);
    }

    public void StartSystemAudioCapture()
    {
        if (_systemAudioCapture != null) return;
        var capture = new WasapiLoopbackCapture();
        if (capture.WaveFormat.Encoding != WaveFormatEncoding.IeeeFloat || capture.WaveFormat.BitsPerSample != 32)
        {
            capture.Dispose();
            throw new NotSupportedException("Формат системного звука устройства не поддерживается.");
        }

        capture.DataAvailable += (_, args) =>
        {
            try
            {
                var source = args.Buffer;
                var sampleCount = args.BytesRecorded / 4;
                if (sampleCount == 0) return;
                var packet = new byte[10 + sampleCount * 2];
                packet[0] = (byte)'K';
                packet[1] = (byte)'I';
                packet[2] = (byte)'R';
                packet[3] = (byte)'A';
                BitConverter.TryWriteBytes(packet.AsSpan(4, 4), capture.WaveFormat.SampleRate);
                BitConverter.TryWriteBytes(packet.AsSpan(8, 2), (short)capture.WaveFormat.Channels);
                for (var i = 0; i < sampleCount; i++)
                {
                    var sample = BitConverter.ToSingle(source, i * 4);
                    var pcm = (short)Math.Clamp((int)Math.Round(sample * short.MaxValue), short.MinValue, short.MaxValue);
                    BitConverter.TryWriteBytes(packet.AsSpan(10 + i * 2, 2), pcm);
                }

                foreach (var peer in _peers.Values)
                {
                    try
                    {
                        if (peer.SystemAudioChannel?.IsOpened == true)
                            peer.SystemAudioChannel.send(packet);
                    }
                    catch { }
                }
            }
            catch (Exception ex) { StatusChanged?.Invoke("Ошибка захвата системного звука: " + ex.Message); }
        };
        capture.RecordingStopped += (_, args) =>
        {
            if (args.Exception != null)
                StatusChanged?.Invoke("Захват системного звука остановлен: " + args.Exception.Message);
        };
        _systemAudioCapture = capture;
        capture.StartRecording();
        StatusChanged?.Invoke("Передача системного звука включена.");
    }

    public void StopSystemAudioCapture()
    {
        var capture = _systemAudioCapture;
        _systemAudioCapture = null;
        if (capture == null) return;
        try { capture.StopRecording(); } catch { }
        capture.Dispose();
        foreach (var peer in _peers.Values)
        {
            lock (peer.SystemAudioLock)
            {
                peer.SystemAudioOutput?.Stop();
                peer.SystemAudioOutput?.Dispose();
                peer.SystemAudioOutput = null;
                peer.SystemAudioBuffer = null;
            }
        }
        StatusChanged?.Invoke("Передача системного звука выключена.");
    }

    private void ReceiveSystemAudio(Peer peer, byte[] packet)
    {
        if (packet.Length <= 10 || packet[0] != 'K' || packet[1] != 'I' || packet[2] != 'R' || packet[3] != 'A')
            return;
        var sampleRate = BitConverter.ToInt32(packet, 4);
        var channels = BitConverter.ToInt16(packet, 8);
        if (sampleRate is < 8000 or > 192000 || channels is < 1 or > 2 || (packet.Length - 10) % 2 != 0)
            return;

        lock (peer.SystemAudioLock)
        {
            if (peer.SystemAudioBuffer == null)
            {
                var format = new WaveFormat(sampleRate, 16, channels);
                peer.SystemAudioBuffer = new BufferedWaveProvider(format)
                {
                    DiscardOnBufferOverflow = true,
                    ReadFully = true
                };
                peer.SystemAudioOutput = new WaveOut();
                if (_outputDeviceIndex >= 0)
                    peer.SystemAudioOutput.DeviceNumber = _outputDeviceIndex;
                peer.SystemAudioOutput.Init(peer.SystemAudioBuffer);
                peer.SystemAudioOutput.Play();
            }
            if (peer.SystemAudioBuffer.WaveFormat.SampleRate != sampleRate ||
                peer.SystemAudioBuffer.WaveFormat.Channels != channels)
                return;
            var audioData = packet.AsSpan(10).ToArray();
            var gain = peer.RemoteSystemAudioVolumePercent / 100.0;
            if (gain <= 0) Array.Clear(audioData);
            else if (Math.Abs(gain - 1.0) > 0.001)
            {
                for (var offset = 0; offset + 1 < audioData.Length; offset += 2)
                {
                    var sample = BitConverter.ToInt16(audioData, offset);
                    var amplified = (short)Math.Clamp((int)Math.Round(sample * gain), short.MinValue, short.MaxValue);
                    BitConverter.GetBytes(amplified).CopyTo(audioData, offset);
                }
            }
            peer.SystemAudioBuffer.AddSamples(audioData, 0, audioData.Length);
        }
    }

    public void SetRemoteSystemAudioVolume(string participantId, int percent)
    {
        if (_peers.TryGetValue(participantId, out var peer))
            peer.RemoteSystemAudioVolumePercent = Math.Clamp(percent, 0, 300);
    }

    public int GetRemoteSystemAudioVolume(string participantId) =>
        _peers.TryGetValue(participantId, out var peer) ? peer.RemoteSystemAudioVolumePercent : 100;

    public void SetDeafened(bool deafened) => _deafened = deafened;

    public bool IsScreenChannelOpen(string participantId) =>
        _peers.TryGetValue(participantId, out var peer) && peer.IsConnected && peer.ScreenChannel?.IsOpened == true;

    public bool NeedsScreenRelay =>
        _peers.Count > 0 && _peers.Values.Any(peer => !peer.IsConnected || peer.ScreenChannel?.IsOpened != true);

    public bool HasRecentAudio(string participantId, TimeSpan? maxAge = null)
    {
        if (!_peers.TryGetValue(participantId, out var peer))
            return false;
        var lastTicks = Interlocked.Read(ref peer.LastAudioPacketTicks);
        var age = maxAge ?? TimeSpan.FromMilliseconds(700);
        return lastTicks > 0 && DateTime.UtcNow.Ticks - lastTicks <= age.Ticks;
    }

    public void SetRemoteVolume(string participantId, int percent)
    {
        if (_peers.TryGetValue(participantId, out var peer))
            peer.RemoteVolumePercent = Math.Clamp(percent, 0, 300);
    }

    public int GetRemoteVolume(string participantId) =>
        _peers.TryGetValue(participantId, out var peer) ? peer.RemoteVolumePercent : 100;

    public async Task StartMicrophoneAsync()
    {
        _microphoneEnabled = true;
        foreach (var peer in _peers.Values)
            await peer.Audio.StartAudio();
        StatusChanged?.Invoke("Микрофон включён.");
    }

    public async Task StopMicrophoneAsync()
    {
        _microphoneEnabled = false;
        foreach (var peer in _peers.Values)
            await peer.Audio.PauseAudio();
        SpeakingChanged?.Invoke(_localId, false);
        StatusChanged?.Invoke("Микрофон выключен.");
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        _microphoneEnabled = false;
        StopSystemAudioCapture();
        foreach (var peer in _peers.Values)
        {
            peer.Connection.Close("application shutdown");
            peer.SystemAudioOutput?.Stop();
            peer.SystemAudioOutput?.Dispose();
            await peer.Audio.Close();
            peer.Encoder.Dispose();
        }
        _peers.Clear();
    }
}