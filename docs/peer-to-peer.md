# Peer-to-Peer Data (WebRTC)

A v3 server can plan a **mesh** session: each player sends game data
directly to each other player on a WebRTC data channel, and the server
only relays the connection setup. For rooms of 2 to 8 players this
removes the relay hop and the server's bandwidth cost. For larger rooms,
and for the trade-offs (exposed player addresses, no server limits on
direct traffic, a relay copy for spectators), read the server's
[choosing a topology](https://ambiguous-interactive.github.io/signal-fish-server/concepts/choosing-a-topology/)
page.

The core package has no WebRTC stack and no new dependency for this. It
has a seam and a controller:

- `IWebRtcDriver` is the seam. A driver wraps one WebRTC stack.
- `MeshController` drives the seam from the server's session plan.

!!! note "Driver status"
    Unity has a driver on `com.unity.webrtc` (see
    [The Unity driver](#the-unity-driver)). Plain .NET has no WebRTC stack
    connected yet: `RtcSessionDriver` does the WebRTC steps, and a .NET
    stack needs only its small port (see
    [Writing a driver](#writing-a-driver)). Until a driver is connected,
    every game uses the server relay, which is always available.

## What the controller does

- It connects each planned peer in the offerer role the server
  assigns (`SessionPeerInfo.Initiate`, `NewPeerMessage.YouInitiate`). It
  never selects a role itself.
- It relays the driver's offers, answers, and ICE candidates with
  `SendSignal`, and gives the driver each remote signal of the current
  plan. Signals of an old generation, or from a player outside the plan,
  are discarded.
- It restarts a handshake when a new plan changes the generation or the
  offerer role, and closes the connection to a player that left or that
  the plan removed.
- While this client is a player in the room, it reports `TransportStatus`
  once when the first peer connects and once when the last peer
  disconnects. When the client leaves the room or becomes a spectator, it
  closes every peer without a final report: the server already ended the
  player role.
- When the client refuses a signal for now (a full send buffer or a
  pending room operation), it keeps the signal and sends it on a later
  poll, before any later driver output.

## Advertise mesh support

The server plans a mesh only for clients that say they can run one. In
`Authenticate`, send protocol version 3, the `webrtc` transport, and a
peer-to-peer topology. Keep `relay` in both lists, so the server can
fall back:

```csharp
client.SendAuthenticate(
    new AuthenticateMessage(
        appId: appId,
        protocolVersion: 3,
        supportedTransports: new[] { "webrtc", "relay" },
        supportedTopologies: new[] { "mesh", "host", "relay" }
    )
);
```

The Rust SDK's `MeshController` adds the same values by itself. Here the
game sends them, so a client without a driver does not ask for a mesh.

## The loop

Both clients implement `IMeshSignaling`, so the controller works with the
[Polling Client](polling-client.md) and the [Async Client](client-api.md).
Give the controller every polled event, then drain it:

```csharp
MeshController mesh = new MeshController(client, driver);

void Update()
{
    client.Poll();
    foreach (PollEvent ev in client.DrainEvents())
    {
        mesh.Apply(ev);
        // Handle the event as usual.
    }

    while (mesh.TryPoll(out MeshPeerEvent peerEvent))
    {
        switch (peerEvent.Kind)
        {
            case MeshPeerEventKind.Connected:
                break; // Send to this peer directly from now on.
            case MeshPeerEventKind.Disconnected:
                break; // Send to this peer through the relay again.
            case MeshPeerEventKind.Data:
                Handle(peerEvent.Peer, peerEvent.Data);
                break;
        }
    }
}
```

To send, call `mesh.Send(peer, bytes)`. It returns `false` when the direct
path to that peer is not open: send through the relay (`SendGameData` or
`SendBinaryGameData`) instead. The relay sends to the whole room, so a
peer with a direct path also gets the relay copy. Send each message
through the relay once, not once for each peer without a direct path.
The Mesh Quick Start sample sends directly only when every peer of the
plan has a direct path, and through the relay otherwise. `mesh.Session`
is the session view the controller folds (`MeshSession`); do not fold
the same events into a second `MeshSession`. Call `mesh.Shutdown()` when
the session ends.

Call all controller members from one thread: the thread that polls the
client.

## The Unity driver

The `com.ambiguous-interactive.signalfish.webrtc` package
(`unity/Adapters/WebRtc`) connects the driver to `com.unity.webrtc` 3.0.
It needs Unity 6, because `com.unity.webrtc` 3.0 does. It is the
package's only new dependency, and the Package Manager installs it.

```csharp
if (SignalFishUnityWebRtc.IsSupported)
{
    driver = SignalFishUnityWebRtc.CreateDriver();
    mesh = new MeshController(client, driver);
}
```

- Each peer gets two data channels: `reliable` (ordered) and
  `unreliable` (unordered, no retransmissions). `mesh.Send` uses the
  reliable channel. For frequent state, call
  `driver.Send(peer, WebRtcChannel.Unreliable, bytes)`.
- A peer that does not connect in 10 seconds is reported disconnected,
  and the game uses the relay. `CreateDriver(TimeSpan)` sets another
  timeout.
- The driver uses the STUN and TURN servers of the server's plan.
- Use the driver and the controller on the main thread:
  `com.unity.webrtc` reports there.
- Call `driver.Dispose()` after `mesh.Shutdown()`.

`com.unity.webrtc` builds for Windows, macOS, Linux, Android, iOS, and
the editor, but not for WebGL. On WebGL the package has a stand-in:
`IsSupported` is `false`, and `CreateDriver` throws
`PlatformNotSupportedException`. A browser game uses the relay. The
sample **Mesh Quick Start** shows the whole loop. The
[Unity validation runbook](unity-validation.md) lists what a player
build must still prove: IL2CPP, iOS, and Android are not verified yet.
CI runs `RtcSessionDriver` and `MeshController` through a server on
Chromium's libwebrtc, the stack that `com.unity.webrtc` wraps: both
offer roles, both channels, a channel that closes and opens again, and
the relay when ICE fails.

## Writing a driver

For a WebRTC stack with the browser API (an `RTCPeerConnection` with
data channels), implement only the port: `IRtcSessionFactory`,
`IRtcSession`, `IRtcDataChannel`, and the two operation types. Then give
the factory to `RtcSessionDriver`. It runs the offer and answer steps,
holds ICE candidates until each description is set, opens the two
channels, and applies the connect timeout. The Unity package is such a
port.

For any other stack, implement `IWebRtcDriver` directly. The contract is
the same as the Rust SDK's `WebRtcDriver`:

| Member | Contract |
|---|---|
| `SetIceServers` | Use these STUN and TURN servers for later connections. |
| `Connect(peer, generation, initiate)` | Start a connection. If `initiate` is `true`, create the offer and give it out as a `Signal` event. Otherwise wait for the remote offer. If the role changes inside one generation, the remote offer can still arrive: accept it or hold the local offer, but do not fail. |
| `OnSignal` | Apply a remote offer, answer, or ICE candidate. |
| `Send` | Send bytes on the peer's data channel (best effort). Return `false` when the channel is not open, also before its `Disconnected` event is polled. Copy the bytes if you keep them. |
| `Disconnect` | Close the connection and discard its queued output. |
| `TryPoll` | Give out the next output: `WebRtcDriverEvent.ForSignal`, `ForConnected`, `ForDisconnected`, or `ForData`, with the generation given to `Connect`. Every call must make progress. |

All members must return without blocking. If the WebRTC stack calls back
on other threads, queue the callbacks and give them out from `TryPoll`.
Emit each connection edge once.

A signal is the JSON value `{"Offer": "<sdp>"}`, `{"Answer": "<sdp>"}`,
or `{"IceCandidate": "<candidate>"}`. `PeerSignal` reads and writes this
shape. By convention, the candidate value is the JSON of an
`RTCIceCandidateInit` (`candidate`, `sdpMid`, `sdpMLineIndex`), as
browsers and the other Signal Fish SDKs send it.

`PeerSignal.ToString()` and `WebRtcDriverEvent.ToString()` return only
the kind and the peer: an SDP holds the ICE password, so do not log
`PeerSignal.Value`.

Test a driver without a network with fakes: the client's own tests drive
`MeshController` with a scripted `IWebRtcDriver` and a recording
`IMeshSignaling`.
