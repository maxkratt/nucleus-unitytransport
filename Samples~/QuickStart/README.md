# Quick Start

The smallest Unity Transport session: one peer hosts or runs a server, others join by address over UDP or WebSocket, and each player moves a capsule with WASD or the arrow keys.

## Requirements

- Nucleus, Unity Transport and the Input System package.
- The Shared sample, imported beside this one.

## Setup

1. Open `Scenes/UnityTransportQuickStart.unity`.
2. Open **Tools > Nucleus**, and on its Build tab press **Rebuild** beside Rebuild Network Prefab Collection once, so `SamplePlayer` is registered.

## Testing

1. Make a Windows build and keep the editor open beside it.
2. In one, choose a protocol and press **Host**.
3. In the other, type `127.0.0.1:<port>` (7777 unless you changed the transport's Port) and press **Join**. Each player's capsule appears in its own colour; move yours and watch it on the other screen. **Leave** stops the session.
4. Repeat with **Server** instead of **Host**, which runs a server with no player of its own, and with the **WebSocket** protocol on both sides.

## WebGL

1. Switch the build target to WebGL and build. The WebGL build module must be installed.
2. A browser build joins over WebSocket only, and cannot host or run a server. Run the server in the editor or a desktop build with the **WebSocket** protocol, or **UDP + WebSocket** so desktop clients join the same server over UDP.
3. A page served over `http` can dial a plain `ws` address. A page served over `https` needs `wss`, which needs a certificate: on the server's Nucleus Unity Transport, set Server Certificate Pem and Server Private Key Pem, and on the browser build's, set Server Common Name to the certificate's host name. The browser connects to that host name and takes only the port from the address you type, so the name must resolve to the server.

## What to look at

- `NetworkManager` holds the whole setup: `UnityCoreManager`, `UnityTransportManager`, `NucleusUnityTransport`, `NetworkPlayerSpawner` and `QuickStartPanel`.
- `QuickStartPanel.Join` is all a join takes: set `NucleusUnityTransport.Addressing` and `RemoteAddress`, then `StartClientAsync`.
- `PlayerMover` (in Shared) moves the capsule only on the peer that controls it; `NetworkTransform` replicates it to the rest. Walk off the ground and the capsule falls, then drops back in above the middle.
