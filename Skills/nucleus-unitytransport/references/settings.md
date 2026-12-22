# Unity Transport settings

## NucleusUnityTransport component (Unity, `Nucleus.Integrations.UnityTransport`)

Values are copied into the engine `UnityTransportSockets` when it is added. The `Addressing`, `RemoteAddress`, `BindAddress`, `WebSocketPath`, `RelayServerData` and `RelayJoinCode` script properties also write through to that engine transport once it exists, applied at the next start; `ConnectingClientValidator` applies at once. Settings changed in the inspector while playing are discarded.

| Serialized field | Default | Engine target |
|---|---|---|
| `_addressing` | `UnityTransportAddressing.Udp` | `UnityTransportSockets.Addressing` (`Udp`, `WebSocket`, `UdpAndWebSocket`, `Relay`) |
| `_remoteAddress` | empty (join own server) | `UnityTransportSockets.RemoteAddress`: an IPv4 address, `[ipv6]:port` or host name, with an optional port; without one, `_port` is used. Ignored under `Relay` and while this peer runs a server |
| `_port` | `7777` | `SetPort`, so `Configuration.ServerPort`: the port a server listens on (both protocols under `UdpAndWebSocket`) and a client dials when its address has none |
| `_bindAddress` | empty (every IPv4 interface, IPv4 only) | `TrySetBindAddress`: a local IPv4 or IPv6 address or `localhost`; anything else is logged as an error. `::` listens on IPv6. Ignored under `Relay` |
| `_webSocketPath` | `/` | `UnityTransportSockets.WebSocketPath`: the URL path a WebSocket server accepts and a WebSocket client dials, with a missing leading slash added. Both peers use the same path, at most 125 bytes. Drawn for `WebSocket` and `UdpAndWebSocket`; ignored under `Relay` |
| `_connectingTimeoutSeconds` | `10` | `Configuration.ConnectingTimeoutSeconds`, turned into Unity Transport's connect attempts at a 1 s interval; `0` uses the connected timeout |
| `_idleTimeoutSeconds` | `15` | `Configuration.ConnectedTimeoutSeconds`, Unity Transport's disconnect timeout; at least 1 s |
| `_maximumConnections` | `250` (at least 1, `MaximumConnectionsFloor`) | `SetMaximumConnections`; a full server refuses at accept, and a host's own client takes one place. The engine's `0` (any number) is reachable only from code |
| `_maximumClientPacketBytes` | `0` (`UnsetMaximumClientPacketBytes`; the inspector shows it in KB) | `UnityTransportSockets.MaximumClientPacketBytes`; a client whose packet, a split reliable one included, would pass it is disconnected before it is joined. Unset uses the engine's `ClientLimits.MaximumPacketBytes` while `ServerManager.ClientLimits` is enabled, and no limit otherwise. Read on every receive; never applied to what a client receives |
| `_serverCertificatePem` | empty | `UnityTransportSockets.ServerCertificatePem`; with the private key, the server is secure (DTLS over UDP, TLS over WebSocket). Ignored under `Relay` |
| `_serverPrivateKeyPem` | empty | `UnityTransportSockets.ServerPrivateKeyPem` |
| `_serverCommonName` | empty | `UnityTransportSockets.ServerCommonName`; set, the client is secure. On WebGL it is the `wss` host, and only the port is taken from `RemoteAddress`. Ignored under `Relay` |
| `_caCertificatePem` | empty (platform trust store) | `UnityTransportSockets.CaCertificatePem`; ignored on WebGL and under `Relay` |

Set from code only, since they cannot be serialized: `RelayServerData` (`RelayServerData?`, the host's allocation data on a host, the join data on a client), `RelayJoinCode` (the host's join code, needed only with host migration under Relay; a Relay server whose session could not open for want of it opens the session once it is set) and `ConnectingClientValidator`.

## UnityTransportSockets (engine)

Engine-only members:

- `ConnectingClientValidator` (`ConnectingClientValidatorHandler`, `bool (string remoteAddress, ReadOnlySpan<byte> connectPayload)`): called on the network loop thread when a client asks to connect, before the engine sees it; `null` admits anyone while there is room. `remoteAddress` has no port, as `Connection.RemoteAddress` has none. A refused client is disconnected with no reason.
- `ConnectPayload` (`byte[]`, at most `MaximumConnectPayloadBytes` = 1300): sent by a client with its request to connect, read by the validator. `null` or empty sends none; a longer one refuses the client's start. Read at the next client start, code only.
- `WebSocketPath` (default `DefaultWebSocketPath`, `/`).
- `SendFailed` (`SendFailedHandler(NetworkRole networkRole, Connection connection, Channel channel, StatusCode statusCode)`): raised on the network loop thread when Unity Transport refuses a packet; a handler that throws is logged.
- `FailedUnreliableSendCount` and `FailedReliableSendCount`: packets Unity Transport refused since the transport was added, counted when `SendFailed` is raised. A refused unreliable packet is dropped; a refused reliable one closes its link.
- `TryGetConnectionStatus(Connection, out UnityTransportConnectionStatus)`: `LatencyMilliseconds`, `SmoothedLatencyMilliseconds`, `MinimumLatencyMilliseconds`, `MaximumLatencyMilliseconds`, `LatencyDeviationMilliseconds`, `ReliablePacketsSent`, `ReliablePacketsReceived`, `ReliablePacketsResent`, `ReliablePacketsDropped`, `ReliablePacketsDuplicated` and `QueuedReliableBytes`. `false` when the Connection has no connected driver link (a host's own client). All measured on the reliable pipeline, so zero until reliable traffic is acknowledged; no packet loss figure.
- `LargestReliablePacketBytes`, `LargestUnreliablePacketBytes`: the largest packet the engine has handed the transport on each channel.
- `UnsetMaximumClientPacketBytes` (`0`).
- `RelayJoinCode`: the join code a Relay host hands the session directory.
- `IsLastConnectRejected`: true when the server closed the client's last link before admitting it (validator, full, denied or stopped). Cleared at each client start.
- `DatagramOverheadBytes` is `1`, the header byte on every reliable piece that says whether another follows. `Configuration.MaximumTransmissionUnit` is set at each driver creation from `MaxMessageSize` (1400) less the reliable pipeline's header for the chosen protocol and security, so the component offers no setting for it.

Pipelines: reliable is `ReliableSequencedPipelineStage` with a window of 128 (both peers must match, so it is fixed) and a resend time capped at 500 ms (750 ms under Relay); unreliable is `NetworkPipeline.Null`, since Nucleus orders state by tick itself.

Queues: each driver's send and receive queue holds 512 packets on a client, and on a server the larger of 512 and 4 times `MaximumConnections` (512 when it is unlimited). A flush queues at most half the send queue as reliable pieces.

## UnityTransportHostMigration component (Nucleus Pro)

Requires `NucleusUnityTransport` on the same GameObject; derives from Nucleus's `NetworkHostMigration`, so **Directory Address** (`newfarm.nucleus-networking.com`) and **Directory Port** (`47778`) come from there, read when the transport is added.

| Member | Default | Meaning |
|---|---|---|
| `_hostedAddress` / `HostedAddress` | empty | The address other peers reach this peer at when it hosts over UDP or WebSocket. Empty uses the bind address, then this machine's first IPv4 address. The port is added unless it names one. At most 64 characters with the port. Ignored under Relay |
| `RelayAllocator` (code only) | `null` | `Task<UnityTransportRelayAllocation?> ()`: creates the allocation a peer taking over under Relay hosts on; `null` result or an exception fails the promotion |
| `RelayJoiner` (code only) | `null` | `Task<RelayServerData?> (string joinCode)`: join data for the new host; `null` means the join code leads nowhere (`CredentialRefused`), an exception is this peer's own failure |

`UnityTransportSessionHost` is the `ISessionHost` behind it, usable without the component. Adapter tags: `unity-transport-address` and `unity-transport-relay`. A join succeeds once the server admits the client, not when the link opens; the join's budget is lent to the connecting timeout and restored.

## Launch arguments

| Flag | Constant | Sets |
|---|---|---|
| `port` | `Transport.PortArgument` | `Configuration.ServerPort` |
| `address` | `UnityTransportSockets.AddressArgument` | `RemoteAddress` |
| `addressing` | `UnityTransportSockets.AddressingArgument` | `Addressing`, a `UnityTransportAddressing` name in any case; a number or unknown name is logged and ignored |

Nothing calls `ApplyCommandLineArguments()` for you; see **nucleus-transports-and-connections**. Call it after the component has added the transport, so the arguments override the inspector.
