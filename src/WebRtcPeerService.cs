using System.Collections.Concurrent;
using System.Text.Json;
using SIPSorcery.Media;
using SIPSorcery.Net;
using SIPSorceryMedia.Windows;

namespace KiriVoice;

/// <summary>One-to-one WebRTC audio peer. The WebSocket is used only for signaling.</summary>
public sealed class WebRtcPeerService : IAsyncDisposable
{
    private sealed class Peer
    {
        public required RTCPeerConnection Connection { get; init; }
        public required WindowsAudioEndPoint Audio { get; init; }
        public readonly ConcurrentQueue<RTCIceCandidateInit> PendingCandidates = new();
        public bool RemoteDescriptionSet;
    }

    private readonly string _localId;
    private readonly Func<string, string, Task> _sendSignal;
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

    public event Action<string>? StatusChanged;

    public WebRtcPeerService(string localId, Func<string, string, Task> sendSignal)
    {
        _localId = localId;
        _sendSignal = sendSignal;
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
        var audio = new WindowsAudioEndPoint(new AudioEncoder(includeOpus: false));
        var peer = new Peer { Connection = pc, Audio = audio };
        pc.addTrack(new MediaStreamTrack(audio.GetAudioSourceFormats(), MediaStreamStatusEnum.SendRecv));
        audio.OnAudioSourceEncodedSample += pc.SendAudio;
        pc.OnAudioFormatsNegotiated += formats =>
        {
            if (formats.Count > 0)
            {
                audio.SetAudioSourceFormat(formats[0]);
                audio.SetAudioSinkFormat(formats[0]);
            }
        };
        pc.OnRtpPacketReceived += (remote, media, packet) =>
        {
            if (media == SDPMediaTypesEnum.audio)
                audio.GotAudioRtp(remote, packet.Header.SyncSource, packet.Header.SequenceNumber,
                    packet.Header.Timestamp, packet.Header.PayloadType, packet.Header.MarkerBit == 1, packet.Payload);
        };
        pc.onicecandidate += candidate =>
        {
            if (candidate != null)
                _ = _sendSignal(remoteId, candidate.toJSON());
        };
        pc.onconnectionstatechange += async state =>
        {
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
        return peer;
    }

    public async Task HandleSignalAsync(string remoteId, string json)
    {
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


    public async Task StartMicrophoneAsync()
    {
        foreach (var peer in _peers.Values)
            await peer.Audio.StartAudio();
    }

    public async Task StopMicrophoneAsync()
    {
        foreach (var peer in _peers.Values)
            await peer.Audio.PauseAudio();
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (var peer in _peers.Values)
        {
            peer.Connection.Close("application shutdown");
            await peer.Audio.Close();
        }
        _peers.Clear();
    }
}
