# Nucleus Unity Transport

A Unity Transport transport for the Nucleus netcode engine, built on `com.unity.transport`, which is part of the editor since Unity 6.5. Players host and join each other by address over UDP, browser builds join over WebSocket, one server can take both at once, and Unity Relay connects players with a join code and no port forwarding. DTLS and TLS secure a direct link with your own certificate.

## Requirements

- Unity 6.5 (6000.5) or later. Unity Transport is built in, so there is nothing else to install for UDP, WebSocket and security.
- Nucleus 0.5.0 or later, in `Assets/Nucleus`.
- For Relay only: the game signs in and allocates, usually through the Multiplayer Services package (`com.unity.services.multiplayer`), and the project is linked to a Unity Cloud project with Relay enabled. The transport itself never calls Unity Services.

## Install

1. Import [Nucleus](https://nucleus-networking.com/).
2. In the Package Manager, **+ > Install package from git URL**, add this package:
   ```
   https://github.com/maxkratt/nucleus-unitytransport.git
   ```
   Optionally append `#v0.x.y` to the URL to choose a specific version.

## Quick start

1. Put `NucleusUnityTransport` on the `UnityCoreManager` GameObject. `UnityTransportManager` uses it in place of the default transport.
2. The host calls `StartHostAsync()`, or a dedicated server calls `StartServerAsync()`.
3. A client sets `NucleusUnityTransport.ServerAddress` to the server's `ip:port` or `host:port` and calls `StartClientAsync()`.

| Shape | Addressing | The client sets |
|---|---|---|
| Desktop players host and join | UDP (default) | `ServerAddress` |
| Browser (WebGL) clients | WebSocket | `ServerAddress` |
| Desktop and browser clients in one game | UDP and WebSocket on the server; each client picks its own | `ServerAddress` |
| No public address, no port forwarding | Relay | `RelayServerData` from a join code |

A WebGL build has no UDP and can only be a client, except under Relay over WebSocket, where it can host too.

### Relay

The game owns Unity Services, sign-in and the allocation, and hands the transport the result:

```csharp
// Host
Allocation allocation = await RelayService.Instance.CreateAllocationAsync(maximumPlayers - 1);
string joinCode = await RelayService.Instance.GetJoinCodeAsync(allocation.AllocationId);
nucleusUnityTransport.Addressing = UnityTransportAddressing.Relay;
nucleusUnityTransport.RelayServerData = allocation.ToRelayServerData("dtls");
await unityTransportManager.StartHostAsync();

// Client
JoinAllocation joinAllocation = await RelayService.Instance.JoinAllocationAsync(joinCode);
nucleusUnityTransport.Addressing = UnityTransportAddressing.Relay;
nucleusUnityTransport.RelayServerData = joinAllocation.ToRelayServerData("dtls");
await unityTransportManager.StartClientAsync();
```

Use `"wss"` in place of `"dtls"` for a browser build. The Relay data decides the address, the port, the protocol and the security, so the inspector's address and certificate settings are ignored. An allocation counts only the players who join, so ask for one fewer than the session's size. The Relay sample shows the whole flow.

## NucleusUnityTransport

The Unity component. Its settings are copied into the engine transport, `UnityTransportSockets`, when the transport manager adds it, so changes made in the inspector while playing are discarded. `Addressing`, `ServerAddress`, `BindAddress`, `RelayServerData` and `ConnectingClientFilter` are also script properties that write through at any time and apply at the next start (the filter at once). While a server runs, a row under the status box shows its protocol and port (such as `UDP 7777`) with a Copy button for the port, or under Relay whether the allocation is established.

### Connection

| Setting | Default | What it does |
|---|---|---|
| Addressing | UDP | How the peers reach each other: UDP, WebSocket (the only direct protocol a browser has), UDP and WebSocket at once on the same port, or Relay. Under UDP and WebSocket a client dials UDP, or WebSocket in a browser. |
| Server's Address | empty | The IP address or host name, with an optional port, a client connects to: `203.0.113.7:7777`, `[2001:db8::7]:7777` or `play.example.com`. Without a port, Port is used. Empty joins this peer's own server, and a client with no server of its own refuses to start. Ignored while this peer runs a server: its client joins that one. |
| Port | `7777` | The port a server listens on, and a client dials when its address has none. A UDP and WebSocket server uses it for both. |
| Bind Address | empty | The local IPv4 or IPv6 address, or `localhost`, a server listens on. Empty listens on every IPv4 interface. |

### Security

Collapsed by default. All of it is ignored under Relay, whose data carries its own security.

| Setting | Default | What it does |
|---|---|---|
| Server Certificate | empty | The server's certificate chain in PEM format. With the private key it makes the server secure: DTLS over UDP, TLS over WebSocket. |
| Server Private Key | empty | The certificate's private key in PEM format. Keep it out of version control where the project is shared. |
| Server Common Name | empty | The name the server's certificate must carry. Setting it makes a client secure. In a browser it is also the host the `wss` address connects to, so the client takes only the port from Server's Address. |
| CA Certificate | empty | The certificate authority a secure client trusts, in PEM format. Empty uses the platform's trust store. Ignored in a browser, which uses its own. |

Clients are not authenticated by certificate. A browser page served over `https` can dial only `wss`, so a WebGL client of a direct server needs a certificate the browser trusts.

### Session

| Setting | Default | What it does |
|---|---|---|
| Maximum Connections | `250` | The most clients the server accepts at once; a full server refuses at accept. A host's own client takes one place. At least 1 here; the engine's 0 (any number) is reachable from code. |
| Maximum Client Packet | 0 (engine limit) | Shown in KiB. The largest packet, a split reliable one included, a client may send the server. A client past it is logged and disconnected, checked before the packet is joined. Zero uses the engine's `ClientLimits.MaximumPacketBytes` while `ServerManager.ClientLimits` is enabled, and no limit otherwise. It never limits what a client receives. |

### Advanced

Collapsed by default, with a summary of its values.

| Setting | Default | What it does |
|---|---|---|
| Connecting Timeout | 10 s | How long a link may spend connecting before it gives up. Zero uses the idle timeout. |
| Idle Timeout | 15 s | How long a peer waits without hearing from the other side before the link drops. At least 1 s. |

### From code

These live on `UnityTransportSockets`, which `AddToAsync` returns and `TransportManager` holds:

- `ConnectingClientFilter`, a `bool (string remoteAddress)` called on the network loop thread before the engine sees a client. Return `false` to refuse it. The client is told nothing, since a Unity Transport disconnect carries no reason; to tell it why, refuse in an authenticator with `ServerManager.DenyClient`. Under Relay every client's address is the Relay server's, so the filter cannot tell clients apart there.
- `RefusedUnreliableSendCount`, the unreliable sends Unity Transport refused, for example when its send queue was full.
- `LargestReliablePacketBytes` and `LargestUnreliablePacketBytes`, the largest packet the engine has handed the transport on each channel, for sizing Maximum Client Packet.

### Launch arguments

Read only when the game calls `ApplyCommandLineArguments()` on the transport, after the component has set its fields.

| Flag | Sets |
|---|---|
| `-port <n>` | Port |
| `-address <host:port>` | `ServerAddress` |
| `-addressing <name>` | `Addressing`: `Udp`, `WebSocket`, `UdpAndWebSocket` or `Relay`, in any case. Anything else is logged and ignored. |

### Simulated network conditions

The network conditions on `UnityTransportManager` (or `SetNetworkConditions` from code) run through Unity Transport's simulator: latency, jitter, packet loss and duplication on each peer's sends. Conditions set before a start can be changed or cleared during the session; conditions first set during a session apply from the next start, with a warning. Out of order delivery and the seed are not supported, and are ignored with a warning. A host's own client joins in process and is never delayed, so judge lag from a separate client.

### Behaviour worth knowing

- A host's own client joins its server in process, with no network link of its own.
- Every link closed by the other end or by a timeout logs its reason once.
- Reliable messages of any size arrive: larger ones are split and joined again, and what Unity Transport has no room for waits in a queue rather than failing. A link with more than 64 MiB waiting is closed. Send bulk state in chunks of 1 MiB or less, because the engine itself allocates heavily for one very large message.
- A kick sends its reason, then closes the link right after the frame's sends. Unity Transport has no linger, so under heavy packet loss the reason can be lost.
- The MTU is set from the chosen protocol and its security: 1,366 bytes of payload over UDP, a little less over WebSocket, DTLS or TLS.

## Samples

Import them from the package's **Samples** tab in the Package Manager. Import **Shared** first: every other sample needs it. Quick Start and Relay each have a README with their scene and a two peer test.

| Sample | What it shows |
|---|---|
| [Shared](Samples~/Shared/README.md) | The sample player (colour, name tag and WASD mover) and the sample skin. |
| [Quick Start](Samples~/QuickStart/README.md) | Host, run a server or join by address over UDP, WebSocket or both, with steps for WebGL and `wss`. Needs the Input System package. |
| [Relay](Samples~/Relay/README.md) | Sign in anonymously, host through Unity Relay, and join with a join code over DTLS or secure WebSocket. Needs the Input System and Multiplayer Services packages; without Multiplayer Services it compiles to nothing. |

The Quick Start and Relay samples spawn networked prefabs: after importing them, open **Tools > Nucleus** and press **Rebuild** beside Rebuild Network Prefab Collection on its Build tab.

## Agent skill

`Skills~/nucleus-unitytransport` is a skill for AI coding agents covering setup, addressing, Relay, security and every setting. Unity does not import tilde folders, so find it in the package folder (`Library/PackageCache/` for a git URL install), and copy it into the folder that holds your project's Nucleus skills.

## Tests

The PlayMode tests (`Nucleus.Integrations.UnityTransport.Tests`) run in the Test Runner when the package is listed under `testables` in `Packages/manifest.json`. They run over loopback and need no network or Unity Cloud project.

## Licence

MIT, see [LICENSE.md](LICENSE.md).
