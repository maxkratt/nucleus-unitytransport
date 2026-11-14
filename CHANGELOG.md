# Changelog

## Nucleus Unity Transport 0.1.0
First release. A Nucleus transport over UDP on Unity Transport (`com.unity.transport`, built into Unity 6.5 and later). Requires Nucleus 0.5.0 and Unity 6.5. Compiles on every platform, including WebGL.
- A host's own client joins its server in process, without a loopback socket. A client with no address joins its own peer's server, and fails to start if there isn't one.
- Kick with a reason, sent before the link closes. Unity Transport has no linger, so heavy packet loss can drop the reason.
- `UnityTransportSockets.ConnectingClientFilter` refuses a client by address before Nucleus sees it. The client gets no reason, because Unity Transport disconnects carry none; use `DenyClient` in an authenticator if you need one.
- Connecting and connected timeouts. A connecting timeout of zero uses the connected timeout.
- Links closed by the other end or by a timeout are logged once, with the reason.
