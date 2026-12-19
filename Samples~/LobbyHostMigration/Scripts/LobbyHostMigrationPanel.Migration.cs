#if NUCLEUS_UNITY_TRANSPORT && NUCLEUS_SAMPLES_MULTIPLAYER_SERVICES
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading.Tasks;
using Nucleus.Connections;
using Nucleus.Integrations.Unity.Systems;
using Nucleus.Managers.Messages;
using Nucleus.Systems;
using Nucleus.Transports;
using Unity.Networking.Transport.Relay;
using Unity.Services.Core;
using Unity.Services.Lobbies;
using Unity.Services.Lobbies.Models;
using UnityEngine;

namespace Nucleus.Integrations.UnityTransport.Samples.LobbyHostMigration
{
    public partial class LobbyHostMigrationPanel
    {
        /// <summary>
        /// Presents the retention token this peer holds to whoever hosts, the moment its client is authenticated.
        /// </summary>
        /// <param name="localClientConnection">This peer's own client Connection.</param>
        /// <remarks>Sent on every join, a first join included, since the host spawns a capsule only when asked.</remarks>
        private void OnLocalClientAuthenticated(Connection localClientConnection)
        {
            if (!localClientConnection.EnsureGetServerConnection(out Connection serverConnection))
                return;

            serverConnection.SendMessage(Channel.Reliable, new LobbyPlayerReturn(_retentionToken));
        }

        /// <summary>
        /// Hands a player the capsule its token retains, or a new one when it holds none that resolves, on the peer that hosts.
        /// </summary>
        /// <param name="messageContext">Where the message came from.</param>
        /// <param name="lobbyPlayerReturn">The token the sender presents.</param>
        private void OnPlayerReturned(in MessageContext messageContext, LobbyPlayerReturn lobbyPlayerReturn)
        {
            if (!_transportManager.IsServerStarted)
                return;

            Connection senderConnection = messageContext.SenderConnection;

            if (TryFindRetainedToken(lobbyPlayerReturn, out ControllerRetentionToken controllerRetentionToken) && _systemManager.TryReclaimController(senderConnection, controllerRetentionToken))
                AddEvent($"Player {senderConnection.Id} took its capsule back.");

            // Recognises a capsule the sender now controls, or spawns one.
            _networkPlayerSpawner.EnsurePlayerObject(senderConnection);

            // A reclaimed capsule is retained again, so it survives the next handover too. A new one is retained as it spawns.
            if (_networkPlayerSpawner.TryGetPlayerObject(senderConnection, out NetworkSystemObject playerNetworkSystemObject))
                playerNetworkSystemObject.SetController(senderConnection, ControllerRetentionPolicy.Retain);
        }

        /// <summary>
        /// Remembers the token the host reserved for this peer's capsule, which the next host is shown.
        /// </summary>
        /// <param name="controllerRetentionToken">The token reserved for this client.</param>
        private void OnLocalControllerRetentionTokenReceived(ControllerRetentionToken controllerRetentionToken) => _retentionToken = controllerRetentionToken;

        /// <summary>
        /// Starts finding the next host after this peer's link to the last one dropped.
        /// </summary>
        private void StartMigration()
        {
            _isMigrating = true;
            _statusText = "The host left. Finding the next one.";
            AddEvent($"Lost the host, {FormatPlayer(_hostPlayerId)}.");
            MigrateAsync();
        }

        /// <summary>
        /// Follows whoever has announced the next reign, or takes over when this peer is elected, passing over players that do not
        /// take over in time.
        /// </summary>
        private async void MigrateAsync()
        {
            int sessionNumber = _sessionNumber;

            // Adoption refuses to run inside the state change that reported the drop, so the handover starts on the next frame.
            await Awaitable.NextFrameAsync();

            if (!IsSession(sessionNumber) || !_isMigrating)
                return;

            if (!_serverManager.IsHostMigrationAvailableInEdition)
            {
                Abandon("This Nucleus edition has no host migration.");

                return;
            }

            if (_lobby is null)
            {
                Abandon("This peer is no longer in the lobby.");

                return;
            }

            HashSet<string> passedOverPlayerIds = new() { _hostPlayerId };
            int nextReign = _reign + 1;

            await RefreshLobbyAsync();

            while (IsSession(sessionNumber) && _isMigrating)
            {
                if (TryFindAnnouncement(nextReign, passedOverPlayerIds, out string hostPlayerId, out string joinCode, out int reign))
                {
                    if (await TryFollowAsync(hostPlayerId, joinCode, reign, sessionNumber) || !IsSession(sessionNumber))
                        return;

                    AddEvent($"Could not reach {FormatPlayer(hostPlayerId)}.");
                    passedOverPlayerIds.Add(hostPlayerId);

                    continue;
                }

                string candidatePlayerId = ElectNextHost(passedOverPlayerIds);

                if (candidatePlayerId is null)
                {
                    Abandon("Nobody is left in the lobby to host.");

                    return;
                }

                if (candidatePlayerId == LocalPlayerId)
                {
                    if (!await TryPromoteAsync(nextReign, sessionNumber) && IsSession(sessionNumber))
                        Abandon("Could not take over hosting.");

                    return;
                }

                _statusText = $"Waiting for {FormatPlayer(candidatePlayerId)} to take over.";

                if (!await WaitForAnnouncementAsync(nextReign, passedOverPlayerIds, candidatePlayerId, sessionNumber) && IsSession(sessionNumber))
                {
                    AddEvent($"{FormatPlayer(candidatePlayerId)} did not take over in time.");
                    passedOverPlayerIds.Add(candidatePlayerId);
                }
            }
        }

        /// <summary>
        /// Finds the host with the highest reign at or past a minimum, among lobby players not passed over.
        /// </summary>
        /// <param name="minimumReign">The lowest reign accepted.</param>
        /// <param name="passedOverPlayerIds">Players to ignore, or <see langword="null"/> for none.</param>
        /// <param name="hostPlayerId">The host's lobby player id when this returns <see langword="true"/>.</param>
        /// <param name="joinCode">The host's Relay join code when this returns <see langword="true"/>.</param>
        /// <param name="reign">The reign the host announced when this returns <see langword="true"/>.</param>
        /// <returns><see langword="true"/> when such a host has published a join code.</returns>
        private bool TryFindAnnouncement(int minimumReign, HashSet<string> passedOverPlayerIds, out string hostPlayerId, out string joinCode, out int reign)
        {
            hostPlayerId = null;
            joinCode = null;
            reign = 0;

            if (_lobby?.Players is null)
                return false;

            foreach (Player player in _lobby.Players)
            {
                if (player.Data is null || (passedOverPlayerIds is not null && passedOverPlayerIds.Contains(player.Id)))
                    continue;

                if (!player.Data.TryGetValue(JoinCodeKey, out PlayerDataObject joinCodeDataObject) || !player.Data.TryGetValue(ReignKey, out PlayerDataObject reignDataObject))
                    continue;

                if (!int.TryParse(reignDataObject.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int playerReign) || playerReign < minimumReign || playerReign <= reign)
                    continue;

                hostPlayerId = player.Id;
                joinCode = joinCodeDataObject.Value;
                reign = playerReign;
            }

            return hostPlayerId is not null;
        }

        /// <summary>
        /// Elects the next host: the first lobby player, in join order, not passed over.
        /// </summary>
        /// <param name="passedOverPlayerIds">The departed host and every player already passed over.</param>
        /// <returns>The elected player's id, or <see langword="null"/> when none is left.</returns>
        /// <remarks>Every survivor reads the same lobby, so every survivor elects the same player without talking to the others.</remarks>
        private string ElectNextHost(HashSet<string> passedOverPlayerIds)
        {
            if (_lobby?.Players is null)
                return null;

            foreach (Player player in _lobby.Players)
            {
                if (!passedOverPlayerIds.Contains(player.Id))
                    return player.Id;
            }

            return null;
        }

        /// <summary>
        /// Waits for a host to announce the next reign, until the timeout or until the elected player leaves the lobby.
        /// </summary>
        /// <param name="nextReign">The reign the next host announces.</param>
        /// <param name="passedOverPlayerIds">Players whose announcements are ignored.</param>
        /// <param name="candidatePlayerId">The elected player being waited for.</param>
        /// <param name="sessionNumber">The session the handover started in.</param>
        /// <returns><see langword="true"/> when an announcement arrived.</returns>
        /// <remarks>Woken by lobby events, and rereads the lobby once before giving up, in case an event was missed.</remarks>
        private async Task<bool> WaitForAnnouncementAsync(int nextReign, HashSet<string> passedOverPlayerIds, string candidatePlayerId, int sessionNumber)
        {
            float deadline = Time.realtimeSinceStartup + _promotionTimeoutSeconds;

            while (true)
            {
                if (TryFindAnnouncement(nextReign, passedOverPlayerIds, out _, out _, out _))
                    return true;

                if (_lobby?.Players is null || !_lobby.Players.Exists(player => player.Id == candidatePlayerId))
                    return false;

                float remainingSeconds = deadline - Time.realtimeSinceStartup;

                if (remainingSeconds <= 0f)
                {
                    await RefreshLobbyAsync();

                    return IsSession(sessionNumber) && TryFindAnnouncement(nextReign, passedOverPlayerIds, out _, out _, out _);
                }

                TaskCompletionSource<bool> lobbyChangedSource = new();
                _lobbyChangedSource = lobbyChangedSource;
                await Task.WhenAny(lobbyChangedSource.Task, DelayAsync(remainingSeconds));

                if (_lobbyChangedSource == lobbyChangedSource)
                    _lobbyChangedSource = null;

                if (!IsSession(sessionNumber) || !_isMigrating)
                    return false;
            }
        }

        /// <summary>
        /// Takes the session over: allocates on Relay, adopts the kept world, hosts, and announces the join code under the next reign.
        /// </summary>
        /// <param name="reign">The reign this peer hosts.</param>
        /// <param name="sessionNumber">The session the handover started in.</param>
        /// <returns><see langword="true"/> when this peer hosts and has announced it.</returns>
        private async Task<bool> TryPromoteAsync(int reign, int sessionNumber)
        {
            _statusText = "Elected. Taking over hosting.";
            AddEvent("Elected to host.");

            (RelayServerData RelayServerData, string JoinCode)? hostedAllocation = await AllocateRelayAsync(GetLobbyConnectionType());

            if (!IsSession(sessionNumber) || hostedAllocation is null || _lobby is null)
                return false;

            // Only now, with somewhere to serve it from: the world this peer was shown becomes its own, under the same identifiers.
            bool isWorldAdopted = _serverManager.TryAdoptRetainedWorld();

            if (!await StartHostingAsync(hostedAllocation.Value.RelayServerData) || !IsSession(sessionNumber) || _lobby is null)
                return false;

            try
            {
                UpdatePlayerOptions updatePlayerOptions = new() { Data = CreateHostPlayerData(hostedAllocation.Value.JoinCode, reign) };
                Lobby lobby = await LobbyService.Instance.UpdatePlayerAsync(_lobby.Id, LocalPlayerId, updatePlayerOptions);

                if (_lobby is not null)
                    _lobby = lobby;
            }
            catch (Exception exception)
            {
                Debug.LogWarning($"[{nameof(LobbyHostMigrationPanel)}] hosts but could not publish its join code: [{exception.Message}].");

                return false;
            }

            // The server can stop while the join code is published, and a stop during a handover is left to the handover.
            if (!IsSession(sessionNumber) || !_transportManager.IsServerStarted)
                return false;

            _reign = reign;
            _hostPlayerId = LocalPlayerId;
            _isMigrating = false;
            _statusText = "Hosting after a handover. The lobby code is unchanged.";
            AddEvent(isWorldAdopted ? "Took the world over and hosted it." : "Hosted a new world: there was none to take over, so the others' kept worlds are replaced.");

            return true;
        }

        /// <summary>
        /// Joins the host that announced the next reign, keeping the world so the new host's snapshot relinks it.
        /// </summary>
        /// <param name="hostPlayerId">The new host's lobby player id.</param>
        /// <param name="joinCode">The new host's Relay join code.</param>
        /// <param name="reign">The reign the new host announced.</param>
        /// <param name="sessionNumber">The session the handover started in.</param>
        /// <returns><see langword="true"/> when this peer's client connected.</returns>
        private async Task<bool> TryFollowAsync(string hostPlayerId, string joinCode, int reign, int sessionNumber)
        {
            _statusText = $"Following the session to {FormatPlayer(hostPlayerId)}.";

            RelayServerData? relayServerData = await JoinRelayAsync(joinCode, GetLobbyConnectionType());

            if (!IsSession(sessionNumber) || relayServerData is null)
                return false;

            if (!await StartClientAndWaitAsync(relayServerData.Value))
            {
                // Still under the kept world's reset mode, so stopping the attempt keeps the world for the next one.
                if (IsSession(sessionNumber))
                    _unityTransportManager.ShutdownAll();

                return false;
            }

            if (!IsSession(sessionNumber))
                return false;

            _reign = reign;
            _hostPlayerId = hostPlayerId;
            _isMigrating = false;
            _statusText = $"Connected to {FormatPlayer(hostPlayerId)} after a handover.";
            AddEvent($"Followed the session to {FormatPlayer(hostPlayerId)}.");

            return true;
        }

        /// <summary>
        /// Rereads the lobby, keeping the copy this peer has when the read fails.
        /// </summary>
        private async Task RefreshLobbyAsync()
        {
            if (_lobby is null)
                return;

            try
            {
                Lobby lobby = await LobbyService.Instance.GetLobbyAsync(_lobby.Id);

                if (_lobby is not null)
                    _lobby = lobby;
            }
            catch (RequestFailedException requestFailedException)
            {
                Debug.LogWarning($"[{nameof(LobbyHostMigrationPanel)}] could not reread the lobby: [{requestFailedException.Message}].");
            }
        }

        /// <summary>
        /// Ends a handover that failed: a peer that started hosting stops, and one that did not is left holding a world it cannot serve.
        /// </summary>
        /// <param name="reason">Why the handover failed.</param>
        private void Abandon(string reason)
        {
            _isMigrating = false;

            if (_transportManager.IsServerStarted)
            {
                Leave($"Could not take over: {reason}");

                return;
            }

            _isSessionLost = true;
            _statusText = $"The session was lost. {reason} Restart to begin a new one.";
            AddEvent(reason);
            LeaveLobby();
        }

        /// <summary>
        /// Retains a new capsule for its player when that player's link drops, so the next host can hand it back.
        /// </summary>
        /// <param name="connection">The player the capsule was spawned for.</param>
        /// <param name="playerNetworkSystemObject">The new capsule.</param>
        private static void OnPlayerObjectSpawned(Connection connection, NetworkSystemObject playerNetworkSystemObject) => playerNetworkSystemObject.SetController(connection, ControllerRetentionPolicy.Retain);

        /// <summary>
        /// Finds the retention token a returning player presents among the systems this peer holds.
        /// </summary>
        /// <param name="lobbyPlayerReturn">The token's two halves, as the player sent them.</param>
        /// <param name="controllerRetentionToken">The matching token when this returns <see langword="true"/>.</param>
        /// <returns><see langword="true"/> when a system carries a valid token with both halves.</returns>
        /// <remarks>Read off a system rather than built from the message, since only the engine issues tokens.</remarks>
        private static bool TryFindRetainedToken(LobbyPlayerReturn lobbyPlayerReturn, out ControllerRetentionToken controllerRetentionToken)
        {
            foreach (NetworkSystemObject networkSystemObject in FindObjectsByType<NetworkSystemObject>())
            {
                if (networkSystemObject.FirstSystem is not { } networkSystem)
                    continue;

                ControllerRetentionToken systemRetentionToken = networkSystem.ControllerRetentionToken;

                if (systemRetentionToken.IsSet && systemRetentionToken.Id == lobbyPlayerReturn.RetentionTokenId && systemRetentionToken.Generation == lobbyPlayerReturn.RetentionTokenGeneration)
                {
                    controllerRetentionToken = systemRetentionToken;

                    return true;
                }
            }

            controllerRetentionToken = default;

            return false;
        }
    }
}
#endif
