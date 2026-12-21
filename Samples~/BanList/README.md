# Ban List

Keeping players out by address: a host kicks, bans or blacklists a connected player, and a banned or kicked client is told why.

## What it shows

- A ban, which lasts until the server stops. The panel is the server's `IClientAuthenticator`, so it has the client's `Connection` and refuses a banned address with `ServerManager.DenyClient(connection, notice)`: the client reads the reason before its link closes.
- A blacklist, one address per line in `UnityTransportBanListBlacklist.txt` under `Application.persistentDataPath`. An admin can edit the file by hand; it is read again each time hosting starts. It is enforced by `NucleusUnityTransport.ConnectingClientValidator`, which runs before the engine knows the client, so a refused client costs the server nothing. It can tell the client nothing either, since a Unity Transport disconnect carries no reason and there is no `Connection` to send a notice on. The client shows the transport's own reason for the close, which says the other end closed the link.
- A reason for a player already in: `Connection.Kick(notice)`.

## Requirements

- Nucleus, Unity Transport and the Input System package.
- The Shared sample, imported beside this one.

## Setup

1. Open `Scenes/UnityTransportBanList.unity`.
2. Open **Tools > Nucleus**, and on its Build tab press **Rebuild** beside Rebuild Network Prefab Collection once, so `SamplePlayer` is registered.

## Testing

1. Make a Windows build and keep the editor open beside it. The sample runs over UDP.
2. In one, press **Host**. In the other, type `127.0.0.1:7777` and press **Join**.
3. On the host press **Kick**; the client shows the reason. Join again.
4. Press **Ban**, and join again; the client is refused with the reason. Press **Unban** and it can join.
5. Press **Blacklist**, then **Stop** and **Host** again; the client is still refused, this time without a reason.

Both peers on one computer share the address `127.0.0.1`, so a ban or a blacklist entry stops every client on it. The host's own client is never listed and is never refused.

## What to look at

- `BanListPanel.OnClientConnecting`: the authenticator, which denies a banned address with its notice or approves the client by its address.
- `BanListPanel.OnConnectingClient`: the validator, which refuses a blacklisted address.
- `BanNotice`: `IsAuthenticationRequired` is false, because a refusal reaches a client that was never authenticated.

## Limits

- An address names a location, not a player. Clients behind one router share an address, and a phone changes address with its network.
- Under Unity Relay every client arrives from the Relay server, so an address bans everyone. A Relay game has the client send a token in `UnityTransportSockets.ConnectPayload` (up to 1300 bytes), which the validator reads as its second argument, and bans the token. The token travels in the clear unless the link is secure.
