# Quick Start

The smallest Unity Transport session: one peer hosts or runs a server, others join by address over UDP or WebSocket, and each player moves a capsule with WASD or the arrow keys.

## Requirements

- Nucleus, Unity Transport and the Input System package.
- The Shared sample, imported beside this one.

## Setup

1. Open `Scenes/UnityTransportQuickStart.unity`.
2. Open **Tools > Nucleus**, and on its Build tab press **Rebuild** beside Rebuild Network Prefab Collection once, so `QuickStartPlayer` is registered.

## Testing

1. Make a Windows build and keep the editor open beside it.
2. In one, choose a protocol and press **Host**.
3. In the other, type `127.0.0.1:<port>` (7777 unless you changed the transport's Port) and press **Join**. Each player's capsule appears in its own colour; move yours and watch it on the other screen. **Leave** stops the session.
4. Repeat with **Server** instead of **Host**, which runs a server with no player of its own, and with the **WebSocket** protocol on both sides.

## What to look at

- `NetworkManager` holds the whole setup: `UnityCoreManager`, `UnityTransportManager`, `NucleusUnityTransport`, `NetworkPlayerSpawner` and `QuickStartPanel`.
- `QuickStartPanel.Join` is all a join takes: set `NucleusUnityTransport.Addressing` and `ServerAddress`, then `StartClientAsync`.
- `PlayerMover` (in Shared) moves the capsule only on the peer that controls it; `NetworkTransform` replicates it to the rest. Walk off the ground and the capsule falls, then drops back in above the middle.
