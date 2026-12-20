# Mesh Quick Start sample

Import this sample, add the `MeshQuickStartSample` component to a
GameObject in two players (two editors, or an editor and a player
build), set the endpoint, app id, game name, and player name in the
inspector, and press Play. When both players have joined, use
**Start Game** from the component's context menu on the room's
authority.

What to look at:

- `Start()` creates the driver with `SignalFishUnityWebRtc.CreateDriver()`
  and gives it to a `MeshController`. On WebGL,
  `SignalFishUnityWebRtc.IsSupported` is `false`, so the sample skips the
  driver and uses the relay only, through the package's browser WebSocket
  transport (`SignalFishWebGLTransport`).
- The `Authenticate` message advertises the `webrtc` transport and the
  `mesh` topology. The server plans a mesh only for clients that do. The
  sample sends `JoinRoom` when the `Authenticated` event arrives, because
  the client refuses a join before then.
- `Update()` gives every polled event to the controller, then drains the
  controller's peer events.
- `SendTick()` sends directly when every peer of the session plan has an
  open direct path. Otherwise it sends once through the server relay,
  which reaches the whole room.

The console shows `direct path ... is open` for each peer when the data
channels open, then `direct from ...` lines. A pair that cannot connect
directly (no route, a blocked UDP port) logs `relay from ...` lines
instead.
