---
name: nucleus-unitytransport
description: Covers the Nucleus transport built on Unity Transport (com.unity.transport, built into Unity 6.5 and later). Explains UnityTransportSockets and the Unity NucleusUnityTransport component, addressing (Udp, WebSocket for WebGL clients, UdpAndWebSocket for both on one server, Relay), RemoteAddress, Port, BindAddress and WebSocketPath, hosting and joining from a WebGL build, Unity Relay through RelayServerData (CreateAllocationAsync, GetJoinCodeAsync, JoinAllocationAsync, ToRelayServerData with dtls or wss) with the game owning Unity Services and sign-in, DTLS and TLS with ServerCertificatePem, ServerPrivateKeyPem, ServerCommonName and CaCertificatePem, ConnectingClientValidator with ConnectPayload (the payload that tells clients apart under Relay), kick reasons without linger, close reasons in the log and in ConnectionStateChange.DisconnectReason, reliable splitting, the send queue and the resend cap, SendFailed, FailedUnreliableSendCount and FailedReliableSendCount, TryGetConnectionStatus and UnityTransportConnectionStatus, MaximumClientPacketBytes, simulated network conditions on Unity Transport's simulator, the -addressing launch argument, host migration through UnityTransportHostMigration (HostedAddress, RelayJoinCode, RelayAllocator, RelayJoiner, UnityTransportSessionHost, UnityTransportRelayAllocation), and the Quick Start, Relay, Ban List and Lobby Host Migration samples. Load it when a project uses Unity Transport or Unity Relay with Nucleus, when code touches any of these names, when a WebGL client cannot connect, or when someone asks how to join by IP, by join code or from a browser with Nucleus.
---

# Nucleus over Unity Transport

The general connection model (transports, Connection lifetime, events, authentication, kicks) belongs to **nucleus-transports-and-connections**. This skill covers only what is specific to Unity Transport.

## Setup

- Unity 6.5 or later, where `com.unity.transport` is built in, and Nucleus 0.8.0 or later in `Assets/Nucleus`. Without `com.unity.transport` the transport compiles to nothing (`NUCLEUS_UNITY_TRANSPORT` comes from the asmdef's `versionDefines`), except `NucleusUnityTransport` and `UnityTransportAddressing`, which stay so scenes keep their references: starting it throws an `InvalidOperationException` saying Unity Transport is not available.
- Put `NucleusUnityTransport` on the `UnityCoreManager` GameObject. `UnityTransportManager` adds it in place of the default `SynapseTransport`.
- The transport owns and disposes its own `NetworkDriver`. It never creates Unity Services, signs in or allocates Relay: the game does, and hands over `RelayServerData`.

Confirm any API against the source in the package (`Packages/com.maxkratt.nucleus.unitytransport/Runtime/`, or `Library/PackageCache/` when installed by git URL) before using it.

## Pick a shape

| Shape | `Addressing` | The client sets |
|---|---|---|
| Desktop players host and join by address | `Udp` (default) | `RemoteAddress` = `"ip:port"` or `"host:port"` |
| Browser (WebGL) clients of a direct server | `WebSocket` | `RemoteAddress` |
| Desktop and browser clients in one game | `UdpAndWebSocket` on the server; a client dials UDP, or WebSocket in a browser | `RemoteAddress` |
| No public address or port forwarding | `Relay` | `RelayServerData` from the join code |

- A host calls `StartHostAsync()`; its own client joins in process with no driver of its own, whatever `RemoteAddress` holds. A pure client sets `RemoteAddress` (written through to the engine transport, applied at the next start) and calls `StartClientAsync()`. An empty `RemoteAddress` joins this peer's own server and refuses to start (`No server to join`) when there is none.
- `RemoteAddress` takes an IPv4 or IPv6 address (`[2001:db8::7]:7777`) or a host name; without a port, `Port` is used. A host name that does not resolve closes with `HostNotFound`.
- A `UdpAndWebSocket` server listens on UDP and WebSocket on the same port number.
- A server's default bind is IPv4 only (`BindAddress` empty): set `BindAddress` to `::` to listen on IPv6.
- `WebSocketPath` (default `/`, a missing leading slash is added) is the URL path a WebSocket server accepts and a WebSocket client dials, for `WebSocket` and the WebSocket half of `UdpAndWebSocket`. Both peers use the same path. Ignored under `Relay`.
- A WebGL build has no UDP and cannot be a direct server: it joins over `WebSocket` (or `UdpAndWebSocket`, which dials WebSocket there), and can host only under `Relay` with `wss` data.

## Relay

The game signs in and allocates, usually through Multiplayer Services (`com.unity.services.multiplayer`):

1. `await UnityServices.InitializeAsync()` and `await AuthenticationService.Instance.SignInAnonymouslyAsync()` (or any other sign-in).
2. Host: `Allocation allocation = await RelayService.Instance.CreateAllocationAsync(maximumPlayers - 1)` (the host is not counted), `string joinCode = await RelayService.Instance.GetJoinCodeAsync(allocation.AllocationId)`, set `Addressing = UnityTransportAddressing.Relay` and `RelayServerData = allocation.ToRelayServerData("dtls")`, then `StartHostAsync()`.
3. Client: `JoinAllocation joinAllocation = await RelayService.Instance.JoinAllocationAsync(joinCode)`, set `Addressing` and `RelayServerData = joinAllocation.ToRelayServerData("dtls")`, then `StartClientAsync()`.

- Use `"wss"` for a browser build, or for both sides to use WebSocket. The data decides the interface (`IsWebSocket`) and the security (`IsSecure`); the certificate settings are ignored (with a warning when the data is secure and a server certificate or common name is set from code; the inspector hides the Security section under Relay), and `RemoteAddress`, `Port` and `BindAddress` are ignored.
- `Relay` without `RelayServerData` refuses to start. A server or a client whose allocation becomes invalid stops or drops with that reason (`AllocationInvalid`). The inspector shows "Allocation established" once the Relay answers.
- Under Relay a client's `Connection.RemoteAddress` on the server is the Relay server's, so `ConnectingClientValidator` cannot tell clients apart.
- The Relay sample (`RelayPanel`, `Scenes/UnityTransportRelay.unity`) shows sign-in, host, copy join code and join, over DTLS or WSS. The project must be linked to a Unity Cloud project with Relay enabled.
- The Lobby Host Migration sample (`LobbyHostMigrationPanel`, `Scenes/UnityTransportLobbyHostMigration.unity`) carries a Relay session to a new host without Newfarm, so it also works in WebGL: hosts publish their join code and reign in Lobby player data, survivors elect the first remaining lobby player, which calls `ServerManager.TryAdoptRetainedWorld` before hosting, and clients present their retention token in a `LobbyPlayerReturn` message to get their capsule back. Every peer sets `DisconnectResetMode.RetainReceivedWorld` and `SystemManager.HostMigrationEnabled`.

## Host migration (Nucleus Pro)

- Add `UnityTransportHostMigration` beside `NucleusUnityTransport`; its presence turns host migration on through a Newfarm directory (public `newfarm.nucleus-networking.com:47778` by default). Start and join as usual: a running server opens a session, and each admitted client learns its `SessionId`. The API on the component (`Migration`, `SessionId`, `TryStartHostingAsync`, `TryJoinAsync`, `TrySurrenderHosting`) comes from Nucleus's `NetworkHostMigration`; see the Nucleus skills for the session model.
- Over UDP or WebSocket the host publishes `HostedAddress` (empty: bind address, then this machine's first IPv4, which reaches only the LAN) plus `Port`. Every peer that may be promoted needs an address the others can reach.
- Under Relay the host publishes its join code: the first host sets `NucleusUnityTransport.RelayJoinCode` beside `RelayServerData`. A Relay server started before `RelayJoinCode` is set plays on without a session and opens it the moment the code is set. The game sets `RelayAllocator` (returns `new UnityTransportRelayAllocation(allocation.ToRelayServerData("dtls"), joinCode)`) and `RelayJoiner` (returns `joinAllocation.ToRelayServerData("dtls")`, or `null` on `RelayExceptionReason.JoinCodeNotFound`). Both run on the main thread. Without them a Relay peer cannot be promoted or follow the session.
- A refused join (validator, full server, `DenyClient`) reports `CredentialRefused`; one nothing answers is `LocalFailure`. Unity Transport opens the link before the server refuses, so a join counts only once the client is admitted.
- No host migration in a WebGL player: the directory speaks plain UDP.

## Security

- A server with both `ServerCertificatePem` and `ServerPrivateKeyPem` set is secure: DTLS over UDP, TLS over WebSocket. Only one of the two set leaves it plain, and the inspector warns.
- A client with `ServerCommonName` set is secure and checks the certificate against that name, trusting `CaCertificatePem` or, when empty, the platform's trust store. A browser ignores `CaCertificatePem` and connects to `ServerCommonName` as the `wss` host, taking only the port from `RemoteAddress`.
- Clients are never authenticated by certificate.
- A wrong common name over DTLS is not reported to the client: it closes with `MaxConnectionAttempts` at the connecting timeout. Over TLS it closes with `AuthenticationFailure` at once.
- A browser page served over `https` can dial only `wss`.

## Admission and identity

- The transport has no identity of its own: `Connection.RemoteAddress` is the client's address (the Relay server's under Relay). Use an `IClientAuthenticator` for real identity.
- To refuse by address before the engine sees the client, set `ConnectingClientValidator`, a `bool (string remoteAddress, ReadOnlySpan<byte> connectPayload)` called on the network loop thread, on the component or on `UnityTransportSockets`. `remoteAddress` is the address without its port (`203.0.113.7`), as `Connection.RemoteAddress` is. A refused client gets no reason, because a Unity Transport disconnect carries none; its `ConnectionStateChange.DisconnectReason` only says the other end closed, and `IsLastConnectRefused` is true. To tell a client why, refuse it with `ServerManager.DenyClient(connection, notice)` in an authenticator, which has the Connection the validator lacks.
- `UnityTransportSockets.ConnectPayload` (up to `MaximumConnectPayloadBytes`, 1300 bytes) is sent by a client with its request to connect and read by the validator as `connectPayload` (empty when none; valid only during the call). It passes through UDP, WebSocket and Relay, so it is how to tell clients apart under Relay. It is in the clear unless the link is secure, and a longer one refuses the client's start. A host's own client sends none.
- Maximum Connections (at least 1 in the inspector) refuses at accept once the server is full. A host's own client takes one place but passes neither the full check nor the validator.

## Behaviour worth knowing

- A close caused by the other end or a timeout is logged once with Unity Transport's `DisconnectReason` and a plain-words cause. The same plain words reach `ConnectionStateChange.DisconnectReason` on a client whose link dropped, on the server for each client that left, and when a server stops itself; it is `null` when this peer closed the link. A WebSocket client leaving is logged on the server as `ProtocolError`.
- Kick reasons are sent, then the link closes right after the frame's sends. Unity Transport has no linger, so under heavy packet loss the reason can be lost.
- Reliable packets of any size are split into MTU pieces and joined again; what the reliable window (128) or send queue has no room for waits in a per-connection queue rather than failing. A link with more than 64 MiB queued is closed. The engine itself allocates heavily for one very large message, so send bulk state in chunks of 1 MiB or less.
- `MaximumClientPacketBytes` disconnects a client whose packet, a split reliable one included, would pass it, checked before it is joined. Unset (`0`), the engine's `ClientLimits.MaximumPacketBytes` applies while `ServerManager.ClientLimits` is enabled.
- The MTU is set at each start from the chosen protocol and its security (for example 1,366 bytes of reliable payload over UDP, less over WebSocket, DTLS or TLS), and a server with two drivers takes the smaller.
- Simulated network conditions (`UnityTransportManager`'s conditions or `SetNetworkConditions`) run on Unity Transport's simulator, send side only on each peer: latency, jitter, loss and duplication. Set before a start they can be changed or cleared mid-session; first set mid-session they apply from the next start with a warning. Out of order and seed are ignored with a warning. The host's own client is never delayed; judge lag from a separate client.
- Sends Unity Transport refuses raise `SendFailed(NetworkRole, Connection, Channel, StatusCode)` on the network loop thread and are counted in `FailedUnreliableSendCount` and `FailedReliableSendCount`. A refused unreliable packet is dropped; a refused reliable one closes its link after the handlers return, so they still see the Connection connected, as does a link with more than 64 MiB waiting. A reliable packet merely queued behind a full window raises nothing.
- The reliable resend time is capped at 500 ms (750 ms under Relay), because Unity Transport otherwise resends the whole window every 200 ms on a slow link. Queues hold 512 packets on a client and the larger of 512 and four per `MaximumConnections` on a server, and a flush queues at most half the send queue as reliable pieces.
- `TryGetConnectionStatus(connection, out UnityTransportConnectionStatus)` reads a link's live status without allocating (a few times a second, not per packet): latest, smoothed, minimum, maximum latency and deviation in ms, and the reliable pipeline's sent, received, resent, dropped and duplicated packets plus `QueuedReliableBytes`. It is `false` for a host's own client. Everything is measured on the reliable pipeline, so it stays zero until reliable traffic is acknowledged; there is no packet loss figure, and a climbing resent count is the nearest sign.

The Ban List sample (`BanListPanel`, `Scenes/UnityTransportBanList.unity`) bans by address in an `IClientAuthenticator` with `DenyClient` and a `BanNotice` message, so the client reads why, and keeps a blacklist file in `ConnectingClientValidator`, which tells the client nothing.

Every field, default and launch argument: [references/settings.md](references/settings.md).
