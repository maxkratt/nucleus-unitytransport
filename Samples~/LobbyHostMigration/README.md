# Lobby Host Migration

Host a session through Unity Relay with a Unity Lobby as the rendezvous, and keep it going when the host leaves: another player takes the world over in place, and everyone else follows. It needs no Newfarm directory, which is reached over UDP. Lobby and Relay over secure WebSocket are reachable from a browser, so the sample compiles for WebGL, though it has not yet been tried in one. Each player moves a capsule with WASD or the arrow keys.

The transport's own host migration (`UnityTransportHostMigration`) goes through Newfarm. This sample does the same handover from game code instead, using the engine calls Newfarm is built on.

## Requirements

- Nucleus Pro, Unity Transport and the Input System package. With Nucleus Free the session ends with its host.
- The Shared sample, imported beside this one.
- The Multiplayer Services package (`com.unity.services.multiplayer`). Without it this sample compiles to nothing.
- The project linked to a Unity Cloud project with Relay and Lobby enabled.

## Setup

1. Link the project in **Edit > Project Settings > Services**.
2. Open `Scenes/UnityTransportLobbyHostMigration.unity`.
3. Open **Tools > Nucleus**, and on its Build tab press **Rebuild** beside Rebuild Network Prefab Collection once, so `SamplePlayer` is registered.

## Testing

1. Make a Windows build. Run two copies and keep the editor open beside them. Each signs in as a player of its own; the buttons wait for "Signed in."
2. In one, pick a protocol and press **Create lobby**. Press **Copy lobby code**.
3. In the other two, paste the code and press **Join lobby**. Move each capsule a little.
4. Press **Leave** on the host. The first player to join is elected, takes over, and hosts. The third follows it. Both keep their capsules where they stood; the old host's capsule disappears once its retention runs out (two minutes by default).
5. Repeat by closing the host's window instead of pressing Leave.
6. A WebGL build can create or join a WebSocket (WSS) lobby. It cannot join a UDP (DTLS) one.

## How it works

- Whoever hosts writes its Relay join code and the session's reign, the number of hosts so far, into its own lobby player data. Any player can write its own data, so a new host never waits for Lobby to hand it the lobby itself. A joining player follows the player with the highest reign.
- Every peer sets `ClientManager.DisconnectResetMode` to `RetainReceivedWorld` and `SystemManager.HostMigrationEnabled` to true, so the world stays standing when the link drops and every capsule carries its retention token to every peer.
- When a client's link drops, every survivor elects the first player in the lobby, in join order, that is not the departed host. The elected player allocates on Relay, calls `ServerManager.TryAdoptRetainedWorld`, starts hosting and publishes its join code under the next reign. The others wait for it and join; the new host's snapshot relinks the world they kept.
- A player that does not take over within the Promotion Timeout is passed over for the next, and a host that cannot be reached is skipped.
- Every client sends `LobbyPlayerReturn` with the retention token of the capsule it controlled. The host hands that capsule back with `SystemManager.TryReclaimController`, or spawns a new one through the `NetworkPlayerSpawner`, which is set to spawn on request.
- The transport never signs in, allocates or touches Lobby; `LobbyHostMigrationPanel` does.

## Limits

- Survivors notice the host is gone only when their link drops, which takes the transport's idle timeout (15 seconds in this scene) when the host crashes rather than leaves.
- A survivor that is cut off on its own, while the host is still up, takes over too, and the session splits in two.
- If two elected players both take over, for example because the first was slow, players follow whichever they see first, and the session can split.
- Joining a lobby during a handover can find the departed host's join code.
- A handover that fails leaves the player holding a world it can neither serve nor clear; restart to play again.
- Each launch signs in under a new anonymous profile, so several copies on one machine are different players. A game keeps one profile per player.
- Lobby removes a player whose connection to it dropped only after its own timeout, and moves lobby ownership then. The session moves sooner, but the heartbeat that keeps the lobby alive is sent by the lobby's owner.
- The token is trusted as it arrives. A game checks the claim against its own authentication first.
