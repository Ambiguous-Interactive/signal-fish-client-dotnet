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
    No driver ships for plain .NET yet. A Unity driver on
    `com.unity.webrtc` is in progress
    ([#188](https://github.com/Ambiguous-Interactive/signal-fish-client-dotnet/issues/188)).
    Until a driver is connected, every game uses the server relay, which
    is always available.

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
`SendBinaryGameData`) instead. `mesh.Session`
is the session view the controller folds (`MeshSession`); do not fold
the same events into a second `MeshSession`. Call `mesh.Shutdown()` when
the session ends.

Call all controller members from one thread: the thread that polls the
client.

## Writing a driver

Implement `IWebRtcDriver` on your WebRTC stack. The contract is the same
as the Rust SDK's `WebRtcDriver`:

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
