# Unity Transport settings

## NucleusUnityTransport component (Unity, `Nucleus.Integrations.UnityTransport`)

Values are copied into the engine `UnityTransportSockets` when it is added. The `Addressing`, `ServerAddress`, `BindAddress` and `RelayServerData` script properties also write through to that engine transport once it exists, applied at the next start; `ConnectingClientFilter` applies at once. Settings changed in the inspector while playing are discarded.

| Serialized field | Default | Engine target |
|---|---|---|
| `_addressing` | `UnityTransportAddressing.Udp` | `UnityTransportSockets.Addressing` (`Udp`, `WebSocket`, `UdpAndWebSocket`, `Relay`) |
| `_serverAddress` | empty (join own server) | `UnityTransportSockets.ServerAddress`: an IPv4 address, `[ipv6]:port` or host name, with an optional port; without one, `_port` is used. Ignored under `Relay` and while this peer runs a server |
| `_port` | `7777` | `SetPort`, so `Configuration.Port`: the port a server listens on (both protocols under `UdpAndWebSocket`) and a client dials when its address has none |
| `_bindAddress` | empty (every IPv4 interface) | `SetBindAddress`: a local IPv4 or IPv6 address or `localhost`; anything else is logged as an error. Ignored under `Relay` |
| `_connectingTimeoutSeconds` | `10` | `Configuration.ConnectingTimeoutSeconds`, turned into Unity Transport's connect attempts at a 1 s interval; `0` uses the connected timeout |
| `_idleTimeoutSeconds` | `15` | `Configuration.ConnectedTimeoutSeconds`, Unity Transport's disconnect timeout; at least 1 s |
| `_maximumConnections` | `250` (at least 1, `MinimumMaximumConnections`) | `SetMaximumConnections`; a full server refuses at accept, and a host's own client takes one place. The engine's `0` (any number) is reachable only from code |
| `_maximumClientPacketBytes` | `0` (`UnsetMaximumClientPacketBytes`; the inspector shows it in KiB) | `UnityTransportSockets.MaximumClientPacketBytes`; a client whose packet, a split reliable one included, would pass it is disconnected before it is joined. Unset uses the engine's `ClientLimits.MaximumPacketBytes` while `ServerManager.ClientLimits` is enabled, and no limit otherwise. Read on every receive; never applied to what a client receives |
| `_serverCertificatePem` | empty | `UnityTransportSockets.ServerCertificatePem`; with the private key, the server is secure (DTLS over UDP, TLS over WebSocket). Ignored under `Relay` |
| `_serverPrivateKeyPem` | empty | `UnityTransportSockets.ServerPrivateKeyPem` |
| `_serverCommonName` | empty | `UnityTransportSockets.ServerCommonName`; set, the client is secure. On WebGL it is the `wss` host, and only the port is taken from `ServerAddress`. Ignored under `Relay` |
| `_caCertificatePem` | empty (platform trust store) | `UnityTransportSockets.CaCertificatePem`; ignored on WebGL and under `Relay` |

Set from code only, since they cannot be serialized: `RelayServerData` (`RelayServerData?`, the host's allocation data on a host, the join data on a client) and `ConnectingClientFilter`.

## UnityTransportSockets (engine)

Engine-only members:

- `ConnectingClientFilter` (`ConnectingClientFilterHandler`, `bool (string remoteAddress)`): called on the network loop thread when a client asks to connect, before the engine sees it; `null` admits anyone while there is room. A refused client is disconnected with no reason.
- `RefusedUnreliableSendCount`: unreliable sends Unity Transport refused since the transport was added, each dropped.
- `LargestReliablePacketBytes`, `LargestUnreliablePacketBytes`: the largest packet the engine has handed the transport on each channel.
- `UnsetMaximumClientPacketBytes` (`0`).
- `DatagramOverheadBytes` is `1`, the header byte on every reliable piece that says whether another follows. `Configuration.MaximumTransmissionUnit` is set at each driver creation from `MaxMessageSize` (1400) less the reliable pipeline's header for the chosen protocol and security, so the component offers no setting for it.

Pipelines: reliable is `ReliableSequencedPipelineStage` with a window of 128 (both peers must match, so it is fixed); unreliable is `NetworkPipeline.Null`, since Nucleus orders state by tick itself.

## Launch arguments

| Flag | Constant | Sets |
|---|---|---|
| `port` | `Transport.PortArgument` | `Configuration.Port` |
| `address` | `UnityTransportSockets.AddressArgument` | `ServerAddress` |
| `addressing` | `UnityTransportSockets.AddressingArgument` | `Addressing`, a `UnityTransportAddressing` name in any case; a number or unknown name is logged and ignored |

Nothing calls `ApplyCommandLineArguments()` for you; see **nucleus-transports-and-connections**. Call it after the component has added the transport, so the arguments override the inspector.
