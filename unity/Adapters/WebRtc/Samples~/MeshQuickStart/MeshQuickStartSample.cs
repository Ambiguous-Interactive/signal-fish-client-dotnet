#nullable enable

namespace SignalFish.Samples
{
    using System;
    using System.Text;
    using SignalFish.Client.Adapters.WebRtc;
    using SignalFish.Client.Core;
    using SignalFish.Client.Polling;
    using SignalFish.Client.Protocol;
    using SignalFish.Client.Transport;
    using SignalFish.Client.V3;
    using UnityEngine;

    /// <summary>
    /// Joins a room with mesh support and sends a tick ten times a second:
    /// on each peer's direct data channel when it is open, else through the
    /// server relay. Use <c>Start Game</c> from the component's context menu
    /// when every player has joined.
    /// </summary>
    public sealed class MeshQuickStartSample : MonoBehaviour
    {
        private const float TickSeconds = 0.1f;

        [SerializeField]
        private string endpoint = "ws://localhost:8080";

        [SerializeField]
        private string appId = "unity-sample";

        [SerializeField]
        private string gameName = "mesh-quick-start";

        [SerializeField]
        private string playerName = "player";

        private SignalFishPollingClient? client;
        private RtcSessionDriver? driver;
        private MeshController? mesh;
        private bool connected;
        private bool inRoom;
        private float nextTick;
        private int tick;

        /// <summary>Asks the server to start the game (the room's authority only).</summary>
        [ContextMenu("Start Game")]
        public void StartGame()
        {
            if (client is not null && connected)
            {
                Admit(client.SendStartGame());
            }
        }

        private async void Start()
        {
#if UNITY_WEBGL && !UNITY_EDITOR
            // The browser has no System.Net.WebSockets: use the package's browser WebSocket transport.
            ITransport transport = new SignalFishWebGLTransport();
#else
            ITransport transport = new WebSocketTransport();
#endif
            client = new SignalFishPollingClient(transport, SystemClock.Instance);
            if (SignalFishUnityWebRtc.IsSupported)
            {
                driver = SignalFishUnityWebRtc.CreateDriver();
                mesh = new MeshController(client, driver);
            }

            try
            {
                await client.ConnectAsync(new Uri(endpoint));
            }
            catch (Exception e)
            {
                Debug.LogException(e);
                return;
            }

            connected = true;

            // The server plans a mesh only for clients that advertise WebRTC and a peer-to-peer topology.
            string[] transports = mesh is null ? new[] { "relay" } : new[] { "webrtc", "relay" };
            string[] topologies = mesh is null
                ? new[] { "relay" }
                : new[] { "mesh", "host", "relay" };
            Admit(
                client.SendAuthenticate(
                    new AuthenticateMessage(
                        appId: appId,
                        protocolVersion: 3,
                        supportedTransports: transports,
                        supportedTopologies: topologies
                    )
                )
            );
        }

        private void Update()
        {
            if (client is null || !connected)
            {
                return;
            }

            client.Poll();
            foreach (PollEvent ev in client.DrainEvents())
            {
                mesh?.Apply(ev);
                Handle(ev);
            }

            while (mesh is not null && mesh.TryPoll(out MeshPeerEvent peerEvent))
            {
                HandlePeer(peerEvent);
            }

            if (Time.time >= nextTick)
            {
                nextTick = Time.time + TickSeconds;
                SendTick();
            }
        }

        private void OnDestroy()
        {
            mesh?.Shutdown();
            driver?.Dispose();
            if (client is not null)
            {
                _ = client.DisposeAsync();
                client = null;
            }
        }

        private void Handle(PollEvent ev)
        {
            switch (ev.Kind)
            {
                case PollEventKind.Authenticated:
                    // A join is admitted only after the server accepts the handshake.
                    Admit(client!.SendJoinRoom(new JoinRoomMessage(gameName, playerName, null)));
                    break;
                case PollEventKind.RoomJoined:
                    Debug.Log($"[SignalFish] joined room {ev.Membership.RoomCode}; marking ready");
                    inRoom = true;
                    Admit(client!.SendPlayerReady());
                    break;
                case PollEventKind.RoomLeft:
                case PollEventKind.Disconnected:
                    inRoom = false;
                    break;
                case PollEventKind.GameData:
                    Debug.Log(
                        $"[SignalFish] relay from {ev.GameData.FromPlayer}: {Encoding.UTF8.GetString(ev.GameData.Payload.Span)}"
                    );
                    break;
                default:
                    break;
            }
        }

        private void HandlePeer(in MeshPeerEvent peerEvent)
        {
            switch (peerEvent.Kind)
            {
                case MeshPeerEventKind.Connected:
                    Debug.Log($"[SignalFish] direct path to {peerEvent.Peer} is open");
                    break;
                case MeshPeerEventKind.Disconnected:
                    Debug.Log(
                        $"[SignalFish] direct path to {peerEvent.Peer} closed; using the relay"
                    );
                    break;
                case MeshPeerEventKind.Data:
                    Debug.Log(
                        $"[SignalFish] direct from {peerEvent.Peer}: {Encoding.UTF8.GetString(peerEvent.Data.Span)}"
                    );
                    break;
                default:
                    break;
            }
        }

        /*
            The relay sends to the whole room, so send directly only when
            every planned peer has a direct path, else once through the relay.
        */
        private void SendTick()
        {
            byte[] payload = Encoding.UTF8.GetBytes("{\"tick\":" + tick++ + "}");
            if (mesh is not null && AllPeersDirect(mesh))
            {
                bool sent = true;
                foreach (MeshPeer peer in mesh.Session.Peers)
                {
                    sent &= mesh.Send(peer.PlayerId, payload);
                }

                if (sent)
                {
                    return;
                }
            }

            if (client is not null && inRoom)
            {
                Admit(client.SendGameData(new GameDataMessage(payload)));
            }
        }

        private static bool AllPeersDirect(MeshController mesh)
        {
            if (!mesh.Session.IsP2p || mesh.Session.Peers.Count == 0)
            {
                return false;
            }

            foreach (MeshPeer peer in mesh.Session.Peers)
            {
                if (!mesh.IsConnected(peer.PlayerId))
                {
                    return false;
                }
            }

            return true;
        }

        private void Admit(CommandSend send)
        {
            if (!send.Accepted)
            {
                Debug.LogWarning($"[SignalFish] command refused: {send.Refusal}");
            }
        }
    }
}
