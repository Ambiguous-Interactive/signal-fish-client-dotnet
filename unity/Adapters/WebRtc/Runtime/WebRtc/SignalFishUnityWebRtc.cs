#if SIGNALFISH_WEBRTC
#nullable enable
namespace SignalFish.Client.Adapters.WebRtc
{
    using System;
    using System.Collections.Generic;
    using System.Runtime.InteropServices;
    using SignalFish.Client.Protocol;
    using SignalFish.Client.V3;
    using Unity.WebRTC;

    /// <summary>
    /// Creates the Signal Fish WebRTC driver on com.unity.webrtc: an
    /// <see cref="RtcSessionDriver"/> whose peer connections are
    /// <c>RTCPeerConnection</c> objects. Give it to a
    /// <see cref="MeshController"/>, and use the driver and the controller
    /// on the main thread (com.unity.webrtc reports there).
    /// </summary>
    public static class SignalFishUnityWebRtc
    {
        /// <summary>
        /// Gets a value indicating whether this platform has the driver. It
        /// is <see langword="false"/> on WebGL, where com.unity.webrtc does
        /// not build: the game uses the server relay there.
        /// </summary>
        public static bool IsSupported => true;

        /// <summary>
        /// Creates a driver with the
        /// <see cref="RtcSessionDriver.DefaultConnectTimeout"/>.
        /// </summary>
        public static RtcSessionDriver CreateDriver() =>
            new RtcSessionDriver(new UnityRtcSessionFactory());

        /// <summary>Creates a driver with a connect timeout.</summary>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="connectTimeout"/> is not positive.</exception>
        public static RtcSessionDriver CreateDriver(TimeSpan connectTimeout) =>
            new RtcSessionDriver(new UnityRtcSessionFactory(), connectTimeout, null);
    }

    /// <summary>
    /// The <see cref="IRtcSessionFactory"/> port on com.unity.webrtc: each
    /// session is an <c>RTCPeerConnection</c> with the room's ICE servers.
    /// TURN servers are used when the server's plan names them.
    /// </summary>
    public sealed class UnityRtcSessionFactory : IRtcSessionFactory
    {
        /// <inheritdoc />
        public IRtcSession Create(IReadOnlyList<IceServerInfo> iceServers, IRtcSessionEvents events)
        {
            if (iceServers is null)
            {
                throw new ArgumentNullException(nameof(iceServers));
            }

            if (events is null)
            {
                throw new ArgumentNullException(nameof(events));
            }

            RTCConfiguration configuration = default;
            configuration.iceServers = ToRtcIceServers(iceServers);
            return new UnityRtcSession(new RTCPeerConnection(ref configuration), events);
        }

        private static RTCIceServer[] ToRtcIceServers(IReadOnlyList<IceServerInfo> servers)
        {
            RTCIceServer[] result = new RTCIceServer[servers.Count];
            for (int i = 0; i < result.Length; i++)
            {
                IceServerInfo server = servers[i];
                string[] urls = new string[server.Urls.Count];
                for (int u = 0; u < urls.Length; u++)
                {
                    urls[u] = server.Urls[u];
                }

                result[i] = new RTCIceServer
                {
                    urls = urls,
                    username = server.Username,
                    credential = server.Credential,
                    credentialType = RTCIceCredentialType.Password,
                };
            }

            return result;
        }
    }

    /// <summary>One <c>RTCPeerConnection</c> behind the <see cref="IRtcSession"/> port.</summary>
    internal sealed class UnityRtcSession : IRtcSession
    {
        private readonly RTCPeerConnection _connection;
        private readonly IRtcSessionEvents _events;
        private readonly List<UnityRtcChannel> _channels = new List<UnityRtcChannel>();
        private bool _disposed;

        internal UnityRtcSession(RTCPeerConnection connection, IRtcSessionEvents events)
        {
            _connection = connection;
            _events = events;
            connection.OnIceCandidate = OnIceCandidate;
            connection.OnDataChannel = OnDataChannel;
            connection.OnConnectionStateChange = OnConnectionStateChange;
        }

        public IRtcDescriptionOperation CreateOffer() =>
            new UnityRtcDescriptionOperation(_connection.CreateOffer());

        public IRtcDescriptionOperation CreateAnswer() =>
            new UnityRtcDescriptionOperation(_connection.CreateAnswer());

        public IRtcOperation SetLocalDescription(RtcDescriptionKind kind, string sdp)
        {
            RTCSessionDescription description = Describe(kind, sdp);
            return new UnityRtcOperation(_connection.SetLocalDescription(ref description));
        }

        public IRtcOperation SetRemoteDescription(RtcDescriptionKind kind, string sdp)
        {
            RTCSessionDescription description = Describe(kind, sdp);
            return new UnityRtcOperation(_connection.SetRemoteDescription(ref description));
        }

        public bool AddIceCandidate(in IceCandidateInit candidate)
        {
            RTCIceCandidateInit init = new RTCIceCandidateInit
            {
                candidate = candidate.Candidate,
                sdpMid = candidate.SdpMid,
                sdpMLineIndex = candidate.SdpMLineIndex,
            };
            if (init.sdpMid is null && init.sdpMLineIndex is null)
            {
                // com.unity.webrtc refuses a candidate with neither; the data section is the only media line.
                init.sdpMLineIndex = 0;
            }

            try
            {
                using RTCIceCandidate iceCandidate = new RTCIceCandidate(init);
                return _connection.AddIceCandidate(iceCandidate);
            }
            catch (ArgumentException)
            {
                // The stack could not parse the candidate.
                return false;
            }
        }

        public IRtcDataChannel CreateDataChannel(string label, bool ordered, int? maxRetransmits)
        {
            RTCDataChannelInit init = new RTCDataChannelInit
            {
                ordered = ordered,
                maxRetransmits = maxRetransmits,
            };
            return Track(_connection.CreateDataChannel(label, init));
        }

        public void Close()
        {
            if (!_disposed)
            {
                _connection.Close();
            }
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _connection.OnIceCandidate = null;
            _connection.OnDataChannel = null;
            _connection.OnConnectionStateChange = null;
            foreach (UnityRtcChannel channel in _channels)
            {
                channel.Dispose();
            }

            _channels.Clear();
            _connection.Dispose();
        }

        private static RTCSessionDescription Describe(RtcDescriptionKind kind, string sdp) =>
            new RTCSessionDescription
            {
                type = kind == RtcDescriptionKind.Answer ? RTCSdpType.Answer : RTCSdpType.Offer,
                sdp = sdp,
            };

        private UnityRtcChannel Track(RTCDataChannel channel)
        {
            UnityRtcChannel port = new UnityRtcChannel(channel, _events);
            _channels.Add(port);
            return port;
        }

        private void OnIceCandidate(RTCIceCandidate candidate)
        {
            int? index = candidate.SdpMLineIndex;
            if (index < 0 || index > ushort.MaxValue)
            {
                index = null;
            }

            _events.OnIceCandidate(
                new IceCandidateInit(
                    candidate.Candidate ?? string.Empty,
                    candidate.SdpMid,
                    index,
                    candidate.UserNameFragment
                )
            );
        }

        private void OnDataChannel(RTCDataChannel channel)
        {
            UnityRtcChannel port = Track(channel);
            _events.OnDataChannel(port);

            // A channel the remote side announced can already be open; then no open callback follows.
            if (channel.ReadyState == RTCDataChannelState.Open)
            {
                _events.OnChannelOpen(port);
            }
        }

        private void OnConnectionStateChange(RTCPeerConnectionState state)
        {
            if (state == RTCPeerConnectionState.Failed || state == RTCPeerConnectionState.Closed)
            {
                _events.OnFailed();
            }
        }
    }

    /// <summary>One <c>RTCDataChannel</c> behind the <see cref="IRtcDataChannel"/> port.</summary>
    internal sealed class UnityRtcChannel : IRtcDataChannel
    {
        // libwebrtc reports a limit that is not set as 65535 (SctpDataChannel's static_cast<uint16_t>(-1)).
        private const ushort NoLimit = ushort.MaxValue;

        public string Label { get; }

        public bool Ordered { get; }

        public int? MaxRetransmits { get; }

        public int? MaxPacketLifeTime { get; }

        private readonly RTCDataChannel _channel;

        internal UnityRtcChannel(RTCDataChannel channel, IRtcSessionEvents events)
        {
            _channel = channel;
            Label = channel.Label;
            Ordered = channel.Ordered;
            MaxRetransmits = Limit(channel.MaxRetransmits);
            MaxPacketLifeTime = Limit(channel.MaxRetransmitTime);
            channel.OnOpen = () => events.OnChannelOpen(this);
            channel.OnClose = () => events.OnChannelClosed(this);
            channel.OnMessage = bytes => events.OnMessage(this, bytes);
        }

        public bool Send(ReadOnlyMemory<byte> data)
        {
            if (_channel.ReadyState != RTCDataChannelState.Open)
            {
                return false;
            }

            if (
                MemoryMarshal.TryGetArray(data, out ArraySegment<byte> segment)
                && segment.Array is byte[] array
                && segment.Offset == 0
                && segment.Count == array.Length
            )
            {
                _channel.Send(array);
            }
            else
            {
                _channel.Send(data.ToArray());
            }

            return true;
        }

        public void Close() => _channel.Close();

        internal void Dispose()
        {
            _channel.OnOpen = null;
            _channel.OnClose = null;
            _channel.OnMessage = null;
            _channel.Dispose();
        }

        private static int? Limit(ushort value) => value == NoLimit ? (int?)null : value;
    }

    /// <summary>A set-description step behind the <see cref="IRtcOperation"/> port.</summary>
    internal sealed class UnityRtcOperation : IRtcOperation
    {
        public bool IsDone => _operation.IsDone;

        public string? ErrorMessage => UnityRtcErrors.Of(_operation);

        private readonly RTCSetSessionDescriptionAsyncOperation _operation;

        internal UnityRtcOperation(RTCSetSessionDescriptionAsyncOperation operation)
        {
            _operation = operation;
        }
    }

    /// <summary>A create-offer or create-answer step behind the <see cref="IRtcDescriptionOperation"/> port.</summary>
    internal sealed class UnityRtcDescriptionOperation : IRtcDescriptionOperation
    {
        public bool IsDone => _operation.IsDone;

        public string? ErrorMessage => UnityRtcErrors.Of(_operation);

        public string Sdp => _operation.Desc.sdp ?? string.Empty;

        private readonly RTCSessionDescriptionAsyncOperation _operation;

        internal UnityRtcDescriptionOperation(RTCSessionDescriptionAsyncOperation operation)
        {
            _operation = operation;
        }
    }

    internal static class UnityRtcErrors
    {
        internal static string? Of(AsyncOperationBase operation)
        {
            if (!operation.IsDone || !operation.IsError)
            {
                return null;
            }

            RTCError error = operation.Error;
            return string.IsNullOrEmpty(error.message) ? error.errorType.ToString() : error.message;
        }
    }
}
#endif
