# Shared

`PlayerNameTag`, which draws the player number of whoever controls an object over it; `PlayerMover`, which walks a player's object with WASD or the arrow keys and puts it back above the origin when it falls off the ground (it compiles only with the Input System package); `UI/SampleSkin`, the GUISkin every sample panel draws with; and the ground and player materials in `Materials/`. Every other sample needs this one imported beside it.

## What it shows

- Showing who controls an object: the tag reads the controller's connection id, which every peer already knows, and draws "Player 2", with "(you)" on the peer that controls it.
- Moving a controlled object only on the peer that controls it.
- Skinning a sample panel with a `GUISkin` whose `Title`, `NameTag` and other named styles `SampleGUI` looks up.

## Using it

Nothing here starts a session. The transport never starts Unity Services, signs in or allocates Relay; the samples use direct UDP or WebSocket addresses, so they need no account.

There is nothing to test on its own: each other sample's test runs it.
