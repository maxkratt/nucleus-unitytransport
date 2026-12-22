# Changelog

## Nucleus Unity Transport 0.8.1

- Use `IsLastConnectRejected` for the most recent connection attempt. `IsLastConnectRefused` remains available as an alias.

- Moved the developer AI skill to `Skills/nucleus-unitytransport` so both Package Manager and .unitypackage installs include it.

## Nucleus Unity Transport 0.8.0

- Aligned the package version with Nucleus 0.8.x and recorded the supported range in package.json.
- Added the nucleus-0.8.0 Git tag for installation through Package Manager. The transport code is unchanged from 0.7.1.

## Nucleus Unity Transport 0.7.1
Requires Nucleus 0.8.0.
- Follows the Nucleus 0.8.0 renames: the transport overrides `AddTransportAsync`, `DeinitializeAsync`, `TrySetBindAddress` and `OnLocalClientLinkStateChanged`, and reads `Configuration.ServerPort`, `NetworkRole` and `Connection.SocketId`.
- `UnityTransportSessionHost.IsHostingLinkUp` and `IsJoinedLinkUp` are now `IsHosting` and `IsJoined`, `UnityTransportSockets.RefusedReliableSendCount` and `RefusedUnreliableSendCount` are now `FailedReliableSendCount` and `FailedUnreliableSendCount`, and `NucleusUnityTransport.MinimumMaximumConnections` is now `MaximumConnectionsFloor`. The old names still work, marked obsolete.
- `UnityTransportSockets.TryGetLinkStatus` is now `TryGetConnectionStatus`, and the `UnityTransportLinkStatus` it returns is now `UnityTransportConnectionStatus`. The old method still works, marked obsolete; code that names the struct takes its new name.
- `UnityTransportSockets.ConnectingClientFilter` and `ConnectingClientFilterHandler`, and `NucleusUnityTransport.ConnectingClientFilter`, are now `ConnectingClientValidator` and `ConnectingClientValidatorHandler`, matching the Steam add-ons. The old names still work, marked obsolete.
- Samples: `SampleGUI.BeginPanel` and `EndPanel` are now `StartPanel` and `StopPanel`.

## Nucleus Unity Transport 0.7.0
- Added `UnityTransportSockets.ConnectPayload`: up to 1,300 bytes a client sends when it connects (a build version, a ticket). Works over UDP, WebSocket and Relay. Under Relay every client has the Relay server's address, so this is how you tell them apart.
- `ConnectingClientFilter` now takes the payload as a second argument: `bool (string remoteAddress, ReadOnlySpan<byte> connectPayload)`.
- `Connection.RemoteAddress` and the filter's address no longer include the port. IPv6 addresses are bare.
- Renamed `ServerAddress` to `RemoteAddress`.
- Added `UnityTransportSockets.SendFailed`, raised when Unity Transport refuses a packet, and `RefusedReliableSendCount`. A refused reliable packet closes the link.
- Added `UnityTransportSockets.TryGetLinkStatus`, returning a `UnityTransportLinkStatus` with round trip times (latest, smoothed, min, max, deviation), reliable packets sent, received, resent, dropped and duplicated, and reliable bytes waiting. There is no packet loss figure: the unreliable channel has no sequence numbers to count from. The inspector shows a client's link while playing.
- `ConnectionStateChange.DisconnectReason` now says why a link closed: on a client that lost its link, on the server for each client that left, and when a server stops on its own.
- Under Relay, a client drops its link as soon as the allocation goes invalid instead of waiting for the timeout.
- Reliable resends wait up to 500 ms (750 ms under Relay), up from Unity Transport's 200 ms. Links with long round trips were resending their whole window.
- Server send and receive queues scale with Maximum Connections: the larger of 512 or four per connection. Reliable pieces use at most half the send queue per flush, which keeps unreliable messages from getting stuck behind a reliable burst.
- Added `WebSocketPath` on `UnityTransportSockets` and `NucleusUnityTransport`. Defaults to `/`.
- Host migration: a Relay server whose join code is set after it starts opens its session once the code is set.
- `NucleusUnityTransport` still compiles without `com.unity.transport`; starting it throws an exception saying the package is missing.
- Added the Ban List sample: kick, ban and blacklist by address, and show a banned client the reason.
- New skin for the sample panels.

## Nucleus Unity Transport 0.6.0
Requires Nucleus 0.6.0.
- Added host migration (Nucleus Pro). Put `UnityTransportHostMigration` next to `NucleusUnityTransport` and the session moves to a new host through a Newfarm directory when the old one leaves. Over UDP or WebSocket the host advertises its Hosted Address and port. Under Relay it advertises its join code (`NucleusUnityTransport.RelayJoinCode`), and the game provides `RelayAllocator` and `RelayJoiner`; the transport still never calls Unity Services. Not available on WebGL, since the directory is UDP only.
- Added `UnityTransportSockets.IsLastConnectRefused`, true when the server closed the link before admitting the client.
- Added the Lobby Host Migration sample: a Relay session that survives its host leaving, using Unity Lobby instead of Newfarm, so it isn't tied to UDP. Players keep their capsules. Needs Multiplayer Services and Nucleus Pro.

## Nucleus Unity Transport 0.5.0
- Added the Shared sample: the sample player (name tag, colour, WASD mover) and the panel skin. The other samples depend on it.
- Added the Quick Start sample: host, run a server or join by address over UDP, WebSocket or both. The README covers WebGL and secure WebSocket.
- Added the Relay sample: host and join with a join code over DTLS or secure WebSocket, desktop or browser. Needs Multiplayer Services.
- README with every setting, the Relay flow and launch arguments.
- Agent skill in `Skills~/nucleus-unitytransport`, with a settings reference.

## Nucleus Unity Transport 0.4.0
- Added the `NucleusUnityTransport` component. Put it on the UnityCoreManager's GameObject and set the transport up in the inspector. Settings are grouped into Connection (Security collapsed), Session and Advanced; fields Relay doesn't use are hidden; the running server shows while playing. Relay data and the connecting client filter are set from code.
- Added simulated network conditions through Unity Transport's simulator: latency, jitter, loss and duplication on each peer's sends. Conditions set before starting can be changed or cleared mid-session. Conditions first set mid-session apply from the next start. Out of order delivery and the seed aren't supported and log a warning.
- Added the `-addressing` launch argument (a `UnityTransportAddressing` name, any case) next to `-port` and `-address`.

## Nucleus Unity Transport 0.3.1
- With `MaximumClientPacketBytes` unset, the engine's `ClientLimits.MaximumPacketBytes` now applies while `ServerManager.ClientLimits` is enabled. Before, a client could grow the server's join buffer without limit.

## Nucleus Unity Transport 0.3.0
- Reliable messages can be any size. Large ones are split to the link's payload size and reassembled in order; a world state of tens of megabytes arrives whole while normal traffic keeps flowing.
- When the reliable window (128 packets) is full, packets queue per link instead of failing. A link with more than 64 MiB queued is closed and the reason logged.
- Added `UnityTransportSockets.MaximumClientPacketBytes`. A client sending a larger packet is disconnected, checked before the packet is reassembled.
- Added `RefusedUnreliableSendCount`.
- Send, receive, reassembly and queue draining don't allocate once warmed up.

## Nucleus Unity Transport 0.2.0
- Added WebSocket, for WebGL builds. A WebGL player can only join over WebSocket, and can only host through Relay over secure WebSocket.
- Added UDP and WebSocket together on one server and port, so desktop and browser players can share a session.
- Added Unity Relay over DTLS or secure WebSocket. The game signs in, allocates and passes `RelayServerData` to the transport, which never calls Unity Services itself. A Relay server stops when its allocation goes invalid.
- Added DTLS (UDP) and TLS (WebSocket) outside Relay, from a PEM certificate and key, with an optional CA certificate and server common name on the client.
- Clients can dial host names.
- Servers listen on IPv4 by default. Set Bind Address to `::` for IPv6.

## Nucleus Unity Transport 0.1.0
First release. A Nucleus transport over UDP on Unity Transport (`com.unity.transport`, built into Unity 6.5 and later). Requires Nucleus 0.5.0 and Unity 6.5. Compiles on every platform, including WebGL.
- A host's own client joins its server in process, without a loopback socket. A client with no address joins its own peer's server, and fails to start if there isn't one.
- Kick with a reason, sent before the link closes. Unity Transport has no linger, so heavy packet loss can drop the reason.
- `UnityTransportSockets.ConnectingClientFilter` refuses a client by address before Nucleus sees it. The client gets no reason, because Unity Transport disconnects carry none; use `DenyClient` in an authenticator if you need one.
- Connecting and connected timeouts. A connecting timeout of zero uses the connected timeout.
- Links closed by the other end or by a timeout are logged once, with the reason.
