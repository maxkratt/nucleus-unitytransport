#if NUCLEUS_UNITY_TRANSPORT
using System;
using System.Collections;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Newfarm.Server;
using NUnit.Framework;
using Nucleus.Integrations.Newfarm;
using Nucleus.Integrations.Unity.Managers.Core;
using Nucleus.Integrations.Unity.Managers.Transports;
using Unity.Networking.Transport.Relay;
using UnityEngine;
using UnityEngine.TestTools;
using Object = UnityEngine.Object;

namespace Nucleus.Integrations.UnityTransport.Tests
{
    public partial class UnityTransportPlayTests
    {
        /// <summary>
        /// The address every host migration peer names itself by, since all of them run on this machine.
        /// </summary>
        private const string LoopbackAddress = "127.0.0.1";
        /// <summary>
        /// The budget a session host is given to start hosting or to join, in milliseconds.
        /// </summary>
        private const uint SessionHostTimeoutMilliseconds = 10_000;
        /// <summary>
        /// The longest a case waits for a session host's join, in seconds, past <see cref="SessionHostTimeoutMilliseconds"/>.
        /// </summary>
        private const float JoinWaitSeconds = 15f;
        /// <summary>
        /// The budget the nothing listening case gives its join, in milliseconds.
        /// </summary>
        private const uint UnansweredJoinTimeoutMilliseconds = 2_000;
        /// <summary>
        /// How far past its budget a join nothing answers may run, in milliseconds, for the driver's last connect attempt and a frame or two.
        /// </summary>
        private const float UnansweredJoinSlackMilliseconds = 1_500f;
        /// <summary>
        /// The connecting timeout the unanswered join must leave on the transport as it found it, in seconds.
        /// </summary>
        private const ushort ConfiguredConnectingTimeoutSeconds = 10;
        /// <summary>
        /// The longest a handover may take, in seconds.
        /// </summary>
        private const float HandoverWaitSeconds = 45f;
        /// <summary>
        /// The join code the Relay callback cases publish and join by.
        /// </summary>
        private const string RelayJoinCode = "TESTJC";

        /// <summary>
        /// The directory a host migration case runs, or <see langword="null"/> when it runs none.
        /// </summary>
        private NewfarmServer _newfarmServer;
        /// <summary>
        /// Stops the directory's loop.
        /// </summary>
        private CancellationTokenSource _directoryCancellationTokenSource;
        /// <summary>
        /// The thread the directory's loop runs on.
        /// </summary>
        private Thread _directoryThread;
        /// <summary>
        /// How many times the Relay callback cases' allocation callback has been called.
        /// </summary>
        private int _relayAllocationCount;
        /// <summary>
        /// Why each session the Relay join code case opened failed to open, in order.
        /// </summary>
        private readonly List<SessionOpenResult> _sessionOpenFailures = new();

        /// <summary>
        /// A session host hosting by address names its address and port, and a second peer's session host joins by that credential, is
        /// admitted, and leaves again.
        /// </summary>
        /// <returns>The coroutine driving the case.</returns>
        [UnityTest]
        [Timeout(60000)]
        public IEnumerator HostMigration_HostingByAddress_NamesItsAddress_AndASecondPeerJoinsByIt()
        {
            ushort port = ProbeFreePort();
            UnityCoreManager hostCoreManager = NewPeer("UdpHost", port, remoteAddress: null, out UnityTransportManager hostTransportManager);
            UnityCoreManager joinerCoreManager = NewPeer("UdpJoiner", port, remoteAddress: null, out UnityTransportManager joinerTransportManager);

            yield return WaitForTask(hostTransportManager.EnsureAddedAsync());
            yield return WaitForTask(joinerTransportManager.EnsureAddedAsync());

            UnityTransportSessionHost hostSessionHost = new((UnityTransportSockets)hostTransportManager.Transports[0]) { HostedAddress = LoopbackAddress };
            UnityTransportSessionHost joinerSessionHost = new((UnityTransportSockets)joinerTransportManager.Transports[0]);

            Task<SessionHostResult> hostingTask = hostSessionHost.StartHostingAsync(SessionHostTimeoutMilliseconds);

            yield return WaitForTask(hostingTask);

            Assert.AreEqual(SessionHostResult.Success, hostingTask.Result, "The session host could not start hosting.");
            Assert.IsTrue(hostSessionHost.IsHosting, "The session host is hosting but its server is not up.");
            Assert.AreEqual($"{LoopbackAddress}:{port}", hostSessionHost.HostedCredential, "The session host did not name its address and port.");
            Assert.AreEqual(UnityTransportSessionHost.AddressAdapterTag, hostSessionHost.AdapterTag, "An address was not filed with addresses.");

            Task<SessionHostResult> joiningTask = joinerSessionHost.JoinAsync(hostSessionHost.HostedCredential, SessionHostTimeoutMilliseconds);

            yield return WaitForTask(joiningTask, JoinWaitSeconds);

            Assert.AreEqual(SessionHostResult.Success, joiningTask.Result, $"The second peer could not join [{hostSessionHost.HostedCredential}].");
            Assert.IsTrue(joinerSessionHost.IsJoined, "The join succeeded but the second peer's link is not up.");
            Assert.IsTrue(IsClientAuthenticated(joinerCoreManager), "The join succeeded before the second peer was admitted.");

            yield return WaitForTask(joinerSessionHost.LeaveAsync());
            Assert.IsFalse(joinerSessionHost.IsJoined, "The second peer's link stayed up after it left.");

            yield return WaitForTask(hostSessionHost.StopHostingAsync());
            Assert.IsFalse(hostSessionHost.IsHosting, "The server stayed up after hosting stopped.");
            Assert.IsFalse(hostCoreManager.CoreManager.TransportManager.IsServerStarted, "The host's server was still started after hosting stopped.");
            Assert.AreEqual(string.Empty, hostSessionHost.HostedCredential, "A peer that stopped hosting still named where it hosts.");
        }

        /// <summary>
        /// A join the host refuses reports the credential unreachable, so a directory hears of it, while a join nothing answers is this
        /// peer's own failure, gives up near its budget and leaves the transport's connecting timeout as it was.
        /// </summary>
        /// <returns>The coroutine driving the case.</returns>
        [UnityTest]
        [Timeout(60000)]
        public IEnumerator HostMigration_JoinRefusedByTheHost_IsCredentialUnreachable_AndUnanswered_IsLocalFailure()
        {
            ushort port = ProbeFreePort();
            NewPeer("UdpHost", port, remoteAddress: null, out UnityTransportManager hostTransportManager);
            NewPeer("UdpJoiner", port, remoteAddress: null, out UnityTransportManager joinerTransportManager);

            yield return WaitForTask(hostTransportManager.EnsureAddedAsync());
            yield return WaitForTask(joinerTransportManager.EnsureAddedAsync());

            UnityTransportSockets hostSockets = (UnityTransportSockets)hostTransportManager.Transports[0];
            hostSockets.ConnectingClientValidator = OnConnectingClientValidated;
            UnityTransportSockets joinerSockets = (UnityTransportSockets)joinerTransportManager.Transports[0];
            joinerSockets.Configuration.ConnectingTimeoutSeconds = ConfiguredConnectingTimeoutSeconds;

            yield return WaitForTask(hostTransportManager.StartServerAsync());

            UnityTransportSessionHost joinerSessionHost = new(joinerSockets);
            Task<SessionHostResult> refusedTask = joinerSessionHost.JoinAsync($"{LoopbackAddress}:{port}", SessionHostTimeoutMilliseconds);

            yield return WaitForTask(refusedTask, JoinWaitSeconds);

            float startedSeconds = Time.realtimeSinceStartup;
            Task<SessionHostResult> unansweredTask = joinerSessionHost.JoinAsync($"{LoopbackAddress}:{ProbeFreePort()}", UnansweredJoinTimeoutMilliseconds);

            yield return WaitForTask(unansweredTask);

            float unansweredMilliseconds = (Time.realtimeSinceStartup - startedSeconds) * 1000f;

            Assert.AreEqual(1, _askedAddresses.Count, "The host's validator was not asked about the joiner exactly once.");
            Assert.AreEqual(SessionHostResult.CredentialRefused, refusedTask.Result, "A join the host refused was not reported as the host's credential being unreachable.");
            Assert.AreEqual(SessionHostResult.LocalFailure, unansweredTask.Result, "A join nothing answered was blamed on the host.");
            Assert.Less(unansweredMilliseconds, UnansweredJoinTimeoutMilliseconds + UnansweredJoinSlackMilliseconds, "A join nothing answered waited well past its budget.");
            Assert.AreEqual(ConfiguredConnectingTimeoutSeconds, joinerSockets.Configuration.ConnectingTimeoutSeconds, "The join's budget was left on the transport.");
        }

        /// <summary>
        /// Under Relay the session host takes its allocation and join code from the game's callbacks: missing or failing callbacks are this
        /// peer's own failure, and a join code that leads to no allocation tells the directory the host is gone.
        /// </summary>
        /// <returns>The coroutine driving the case.</returns>
        /// <remarks>No Relay server is reached: the allocation hosts on fabricated data, which the server accepts at once.</remarks>
        [UnityTest]
        [Timeout(60000)]
        public IEnumerator HostMigration_UnderRelay_UsesTheGameCallbacks_AndMapsTheirFailures()
        {
            NewPeer("RelayPeer", ProbeFreePort(), remoteAddress: null, UnityTransportAddressing.Relay, secureCommonName: null, out UnityTransportManager unityTransportManager);

            yield return WaitForTask(unityTransportManager.EnsureAddedAsync());

            UnityTransportSockets unityTransportSockets = (UnityTransportSockets)unityTransportManager.Transports[0];
            UnityTransportSessionHost unityTransportSessionHost = new(unityTransportSockets);
            Task<SessionHostResult> noAllocatorTask;
            Task<SessionHostResult> noJoinerTask;
            Task<SessionHostResult> throwingJoinTask;
            Task<SessionHostResult> unknownJoinCodeTask;
            LogAssert.ignoreFailingMessages = true;

            try
            {
                noAllocatorTask = unityTransportSessionHost.StartHostingAsync(SessionHostTimeoutMilliseconds);

                yield return WaitForTask(noAllocatorTask);

                noJoinerTask = unityTransportSessionHost.JoinAsync(RelayJoinCode, SessionHostTimeoutMilliseconds);

                yield return WaitForTask(noJoinerTask);

                unityTransportSessionHost.RelayJoiner = JoinRelayUnreachableAsync;
                throwingJoinTask = unityTransportSessionHost.JoinAsync(RelayJoinCode, SessionHostTimeoutMilliseconds);

                yield return WaitForTask(throwingJoinTask);

                unityTransportSessionHost.RelayJoiner = JoinRelayCodeUnknownAsync;
                unknownJoinCodeTask = unityTransportSessionHost.JoinAsync(RelayJoinCode, SessionHostTimeoutMilliseconds);

                yield return WaitForTask(unknownJoinCodeTask);
            }
            finally
            {
                LogAssert.ignoreFailingMessages = false;
            }

            Assert.AreEqual(SessionHostResult.LocalFailure, noAllocatorTask.Result, "Hosting under Relay without an allocation callback did not fail locally.");
            Assert.AreEqual(SessionHostResult.LocalFailure, noJoinerTask.Result, "Joining under Relay without a join callback did not fail locally.");
            Assert.AreEqual(SessionHostResult.LocalFailure, throwingJoinTask.Result, "A join callback that threw was blamed on the host.");
            Assert.AreEqual(SessionHostResult.CredentialRefused, unknownJoinCodeTask.Result, "A join code that leads nowhere was not reported as unreachable.");

            unityTransportSessionHost.RelayAllocator = AllocateFakeRelayAsync;
            Task<SessionHostResult> hostingTask = unityTransportSessionHost.StartHostingAsync(SessionHostTimeoutMilliseconds);

            yield return WaitForTask(hostingTask);

            Assert.AreEqual(SessionHostResult.Success, hostingTask.Result, "Hosting under Relay with an allocation callback failed.");
            Assert.AreEqual(1, _relayAllocationCount, "The allocation callback was not called exactly once.");
            Assert.AreEqual(UnityTransportSessionHost.RelayAdapterTag, unityTransportSessionHost.AdapterTag, "A join code was not filed with join codes.");
            Assert.AreEqual(RelayJoinCode, unityTransportSessionHost.HostedCredential, "The Relay host did not name its join code.");
            Assert.AreEqual(RelayJoinCode, unityTransportSockets.RelayJoinCode, "The allocation's join code was not set on the transport.");

            yield return WaitForTask(unityTransportSessionHost.StopHostingAsync());
        }

        /// <summary>
        /// Three peers in one session, against a directory run in the editor: the host leaves, one survivor is promoted and hosts at its own
        /// address, and the other rejoins it in the same session.
        /// </summary>
        /// <returns>The coroutine driving the case.</returns>
        /// <remarks>Ignored with a Free <c>Nucleus.dll</c>, which has no sessions.</remarks>
        [UnityTest]
        [Timeout(120000)]
        public IEnumerator HostMigration_ThreePeers_TheHostLeaves_OneSurvivorIsPromotedAndTheOtherRejoinsIt()
        {
            ushort directoryPort = StartDirectory();
            ushort hostPort = ProbeFreePort();
            ushort firstSurvivorPort = ProbeFreePort();
            ushort secondSurvivorPort = ProbeFreePort();

            UnityCoreManager hostCoreManager = NewHostMigrationPeer("UdpHost", directoryPort, hostPort, hostPort, out UnityTransportManager hostTransportManager, out UnityTransportHostMigration hostHostMigration);

            if (!hostCoreManager.CoreManager.ServerManager.IsHostMigrationAvailableInEdition)
                Assert.Ignore("Host migration needs Nucleus Pro.");

            UnityCoreManager firstSurvivorCoreManager = NewHostMigrationPeer("UdpFirstSurvivor", directoryPort, firstSurvivorPort, hostPort, out UnityTransportManager firstSurvivorTransportManager, out UnityTransportHostMigration firstSurvivorHostMigration);
            UnityCoreManager secondSurvivorCoreManager = NewHostMigrationPeer("UdpSecondSurvivor", directoryPort, secondSurvivorPort, hostPort, out UnityTransportManager secondSurvivorTransportManager, out UnityTransportHostMigration secondSurvivorHostMigration);

            yield return WaitForTask(hostTransportManager.EnsureAddedAsync());
            yield return WaitForTask(firstSurvivorTransportManager.EnsureAddedAsync());
            yield return WaitForTask(secondSurvivorTransportManager.EnsureAddedAsync());

            LogAssert.ignoreFailingMessages = true;

            try
            {
                yield return WaitForTask(hostTransportManager.StartServerAsync());
                yield return WaitUntil(() => hostHostMigration.Migration.State is NewfarmHostMigrationState.Hosting);
                Assert.AreEqual(NewfarmHostMigrationState.Hosting, hostHostMigration.Migration.State, "The host never opened a session with the directory.");

                ulong sessionId = hostHostMigration.SessionId;

                yield return WaitForTask(firstSurvivorTransportManager.StartClientAsync());
                yield return WaitForTask(secondSurvivorTransportManager.StartClientAsync());
                yield return WaitUntil(() => firstSurvivorHostMigration.SessionId == sessionId && secondSurvivorHostMigration.SessionId == sessionId);
                Assert.AreEqual(sessionId, firstSurvivorHostMigration.SessionId, "The first client was never told which session it is in.");
                Assert.AreEqual(sessionId, secondSurvivorHostMigration.SessionId, "The second client was never told which session it is in.");

                Object.Destroy(hostCoreManager.gameObject);

                yield return WaitUntil(() => IsHandedOver(firstSurvivorHostMigration, secondSurvivorCoreManager, secondSurvivorHostMigration) || IsHandedOver(secondSurvivorHostMigration, firstSurvivorCoreManager, firstSurvivorHostMigration), HandoverWaitSeconds);
            }
            finally
            {
                LogAssert.ignoreFailingMessages = false;
            }

            bool isFirstPromoted = firstSurvivorHostMigration.Migration.State is NewfarmHostMigrationState.Hosting;
            UnityTransportHostMigration promotedHostMigration = isFirstPromoted ? firstSurvivorHostMigration : secondSurvivorHostMigration;
            UnityTransportHostMigration rejoinedHostMigration = isFirstPromoted ? secondSurvivorHostMigration : firstSurvivorHostMigration;
            UnityCoreManager rejoinedCoreManager = isFirstPromoted ? secondSurvivorCoreManager : firstSurvivorCoreManager;
            UnityTransportManager rejoinedTransportManager = isFirstPromoted ? secondSurvivorTransportManager : firstSurvivorTransportManager;
            ushort promotedPort = isFirstPromoted ? firstSurvivorPort : secondSurvivorPort;

            Assert.AreEqual(NewfarmHostMigrationState.Hosting, promotedHostMigration.Migration.State, $"No survivor was promoted: the first is [{firstSurvivorHostMigration.Migration.State}], the second [{secondSurvivorHostMigration.Migration.State}].");
            Assert.AreEqual(NewfarmHostMigrationState.Joined, rejoinedHostMigration.Migration.State, "The other survivor is not playing in the session.");
            Assert.IsTrue(IsClientAuthenticated(rejoinedCoreManager), "The other survivor was never admitted by the promoted peer.");
            Assert.AreEqual($"{LoopbackAddress}:{promotedPort}", ((UnityTransportSockets)rejoinedTransportManager.Transports[0]).RemoteAddress, "The other survivor did not rejoin at the promoted peer's address.");
            Assert.AreEqual(promotedHostMigration.SessionId, rejoinedHostMigration.SessionId, "The survivors are not in the same session.");
        }

        /// <summary>
        /// A Relay server that starts before the game has set its join code plays on without a session, which fails to open once, and
        /// opens the moment the join code is set.
        /// </summary>
        /// <returns>The coroutine driving the case.</returns>
        /// <remarks>Ignored with a Free <c>Nucleus.dll</c>, which has no sessions. No Relay server is reached: the allocation is fabricated data.</remarks>
        [UnityTest]
        [Timeout(120000)]
        public IEnumerator HostMigration_RelayServerWithoutJoinCode_FailsToOpenOnce_AndOpensWhenTheCodeIsSet()
        {
            ushort directoryPort = StartDirectory();
            UnityCoreManager hostCoreManager = NewRelayHostMigrationPeer("RelayHost", directoryPort, out UnityTransportManager hostTransportManager, out NucleusUnityTransport nucleusUnityTransport, out UnityTransportHostMigration hostHostMigration);

            if (!hostCoreManager.CoreManager.ServerManager.IsHostMigrationAvailableInEdition)
                Assert.Ignore("Host migration needs Nucleus Pro.");

            yield return WaitForTask(hostTransportManager.EnsureAddedAsync());

            hostHostMigration.Migration.SessionOpenFailed += OnSessionOpenFailedRecorded;
            LogAssert.ignoreFailingMessages = true;

            try
            {
                yield return WaitForTask(hostTransportManager.StartServerAsync());
                yield return WaitUntil(() => _sessionOpenFailures.Count > 0);

                Assert.AreEqual(1, _sessionOpenFailures.Count, "The session did not fail to open exactly once.");
                Assert.AreEqual(SessionOpenResult.HostedCredentialUnavailable, _sessionOpenFailures[0], "The session failed to open for another reason than the missing join code.");
                Assert.AreNotEqual(NewfarmHostMigrationState.Hosting, hostHostMigration.Migration.State, "The session was hosting before the join code was set.");

                yield return WaitSeconds(QuietWaitSeconds);

                Assert.AreEqual(1, _sessionOpenFailures.Count, "The session tried to open again before the join code was set.");

                nucleusUnityTransport.RelayJoinCode = RelayJoinCode;

                yield return WaitUntil(() => hostHostMigration.Migration.State is NewfarmHostMigrationState.Hosting);
            }
            finally
            {
                hostHostMigration.Migration.SessionOpenFailed -= OnSessionOpenFailedRecorded;
                LogAssert.ignoreFailingMessages = false;
            }

            Assert.AreEqual(NewfarmHostMigrationState.Hosting, hostHostMigration.Migration.State, "The session never opened once the join code was set.");
            Assert.AreNotEqual(NewfarmHostMigration.UnsetSessionId, hostHostMigration.SessionId, "The session holds no id after it opened.");
            Assert.AreEqual(1, _sessionOpenFailures.Count, "Setting the join code failed the session again.");
        }

        /// <summary>
        /// Records why a session failed to open.
        /// </summary>
        /// <param name="sessionOpenResult">Why the session could not be opened.</param>
        private void OnSessionOpenFailedRecorded(SessionOpenResult sessionOpenResult) => _sessionOpenFailures.Add(sessionOpenResult);

        /// <summary>
        /// Creates a peer addressed through Relay on fabricated data, with no join code, whose <see cref="NucleusUnityTransport"/> has a
        /// <see cref="UnityTransportHostMigration"/> beside it, pointed at the case's directory.
        /// </summary>
        /// <param name="objectName">The name of the object.</param>
        /// <param name="directoryPort">The port the directory listens on.</param>
        /// <param name="unityTransportManager">The peer's transport manager.</param>
        /// <param name="nucleusUnityTransport">The peer's transport component.</param>
        /// <param name="unityTransportHostMigration">The peer's host migration component.</param>
        /// <returns>The peer's core manager.</returns>
        private UnityCoreManager NewRelayHostMigrationPeer(string objectName, ushort directoryPort, out UnityTransportManager unityTransportManager, out NucleusUnityTransport nucleusUnityTransport, out UnityTransportHostMigration unityTransportHostMigration)
        {
            GameObject peerObject = new(objectName);
            peerObject.SetActive(false);
            _createdObjects.Add(peerObject);

            UnityCoreManager unityCoreManager = peerObject.AddComponent<UnityCoreManager>();
            unityTransportManager = peerObject.AddComponent<UnityTransportManager>();

            ushort port = ProbeFreePort();
            nucleusUnityTransport = peerObject.AddComponent<NucleusUnityTransport>();
            nucleusUnityTransport.Addressing = UnityTransportAddressing.Relay;
            nucleusUnityTransport.RelayServerData = NewFakeRelayServerData(isWebSocket: false, port);

            unityTransportHostMigration = peerObject.AddComponent<UnityTransportHostMigration>();
            unityTransportHostMigration.DirectoryAddress = LoopbackAddress;
            unityTransportHostMigration.DirectoryPort = directoryPort;

            peerObject.SetActive(true);

            return unityCoreManager;
        }

        /// <summary>
        /// Creates a peer whose <see cref="NucleusUnityTransport"/> has a <see cref="UnityTransportHostMigration"/> beside it, pointed at the
        /// case's directory.
        /// </summary>
        /// <param name="objectName">The name of the object.</param>
        /// <param name="directoryPort">The port the directory listens on.</param>
        /// <param name="port">The port the peer listens on when it hosts.</param>
        /// <param name="remotePort">The port of the host the peer joins first.</param>
        /// <param name="unityTransportManager">The peer's transport manager.</param>
        /// <param name="unityTransportHostMigration">The peer's host migration component.</param>
        /// <returns>The peer's core manager.</returns>
        /// <remarks>Both components read their settings when the transport is added, so they are set while the peer is inactive.</remarks>
        private UnityCoreManager NewHostMigrationPeer(string objectName, ushort directoryPort, ushort port, ushort remotePort, out UnityTransportManager unityTransportManager, out UnityTransportHostMigration unityTransportHostMigration)
        {
            GameObject peerObject = new(objectName);
            peerObject.SetActive(false);
            _createdObjects.Add(peerObject);

            UnityCoreManager unityCoreManager = peerObject.AddComponent<UnityCoreManager>();
            unityTransportManager = peerObject.AddComponent<UnityTransportManager>();

            NucleusUnityTransport nucleusUnityTransport = peerObject.AddComponent<NucleusUnityTransport>();
            SetSerializedField(nucleusUnityTransport, "_port", port);
            nucleusUnityTransport.RemoteAddress = $"{LoopbackAddress}:{remotePort}";

            unityTransportHostMigration = peerObject.AddComponent<UnityTransportHostMigration>();
            unityTransportHostMigration.DirectoryAddress = LoopbackAddress;
            unityTransportHostMigration.DirectoryPort = directoryPort;
            unityTransportHostMigration.HostedAddress = LoopbackAddress;

            peerObject.SetActive(true);

            return unityCoreManager;
        }

        /// <summary>
        /// Returns whether a session has moved to one survivor and the other has rejoined it.
        /// </summary>
        /// <param name="promotedHostMigration">The survivor expected to host.</param>
        /// <param name="rejoinedCoreManager">The survivor expected to have rejoined.</param>
        /// <param name="rejoinedHostMigration">That survivor's host migration component.</param>
        /// <returns><see langword="true"/> once the first hosts and the second is playing and admitted.</returns>
        private static bool IsHandedOver(UnityTransportHostMigration promotedHostMigration, UnityCoreManager rejoinedCoreManager, UnityTransportHostMigration rejoinedHostMigration) =>
            promotedHostMigration.Migration.State is NewfarmHostMigrationState.Hosting && rejoinedHostMigration.Migration.State is NewfarmHostMigrationState.Joined && IsClientAuthenticated(rejoinedCoreManager);

        /// <summary>
        /// Hands back a Relay allocation on fabricated data with the case's join code.
        /// </summary>
        /// <returns>The allocation.</returns>
        private Task<UnityTransportRelayAllocation?> AllocateFakeRelayAsync()
        {
            _relayAllocationCount++;

            UnityTransportRelayAllocation relayAllocation = new(NewFakeRelayServerData(isWebSocket: false, ProbeFreePort()), RelayJoinCode);

            return Task.FromResult<UnityTransportRelayAllocation?>(relayAllocation);
        }

        /// <summary>
        /// Fails a Relay join as a lost line to Unity Services would.
        /// </summary>
        /// <param name="joinCode">The join code asked for.</param>
        /// <returns>A faulted Task.</returns>
        private static Task<RelayServerData?> JoinRelayUnreachableAsync(string joinCode) => Task.FromException<RelayServerData?>(new InvalidOperationException($"Unity Services could not be reached for [{joinCode}]."));

        /// <summary>
        /// Answers a Relay join as a join code with no allocation behind it.
        /// </summary>
        /// <param name="joinCode">The join code asked for.</param>
        /// <returns>A Task holding no join data.</returns>
        private static Task<RelayServerData?> JoinRelayCodeUnknownAsync(string joinCode) => Task.FromResult<RelayServerData?>(null);

        /// <summary>
        /// Runs a directory on a free loopback port for the case, on its own thread.
        /// </summary>
        /// <returns>The port the directory listens on.</returns>
        private ushort StartDirectory()
        {
            ushort directoryPort = ProbeFreePort();

            _newfarmServer = new(new() { Port = directoryPort });
            _directoryCancellationTokenSource = new();

            CancellationToken cancellationToken = _directoryCancellationTokenSource.Token;
            NewfarmServer newfarmServer = _newfarmServer;
            _directoryThread = new(() => newfarmServer.Run(cancellationToken)) { IsBackground = true, Name = "Unity Transport Host Migration Play Test Directory" };
            _directoryThread.Start();

            return directoryPort;
        }

        /// <summary>
        /// Stops the case's directory, if it ran one, and forgets the Relay callback count.
        /// </summary>
        private void StopDirectory()
        {
            _relayAllocationCount = 0;
            _sessionOpenFailures.Clear();

            if (_newfarmServer is null)
                return;

            // The loop is let finish before the server it runs is disposed under it.
            _directoryCancellationTokenSource.Cancel();
            _directoryThread.Join(2000);
            _newfarmServer.Dispose();
            _directoryCancellationTokenSource.Dispose();

            _newfarmServer = null;
            _directoryCancellationTokenSource = null;
            _directoryThread = null;
        }
    }
}
#endif
