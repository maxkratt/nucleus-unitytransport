#if NUCLEUS_UNITY_TRANSPORT
using System;
using System.Collections;
using System.Collections.Generic;
using NUnit.Framework;
using Nucleus.Components;
using Nucleus.Connections;
using Nucleus.Integrations.Unity.Managers.Core;
using Nucleus.Integrations.Unity.Managers.Transports;
using Nucleus.Managers.Core;
using Nucleus.Managers.Messages;
using Nucleus.Serializers;
using Nucleus.Systems;
using Nucleus.Transports;
using UnityEngine;
using UnityEngine.TestTools;

namespace Nucleus.Integrations.UnityTransport.Tests
{
    public partial class UnityTransportPlayTests
    {
        /// <summary>
        /// How many numbered messages each direction and channel carries in the channel case.
        /// </summary>
        private const int SequencedMessageCount = 200;
        /// <summary>
        /// How many numbered messages the channel case sends a frame, so the unreliable ones stay within what the driver takes at once.
        /// </summary>
        private const int SequencedMessagesPerFrame = 20;
        /// <summary>
        /// The size of the reliable burst the unreliable probe is sent behind, in bytes.
        /// </summary>
        private const int BurstBytes = 4 * 1024 * 1024;
        /// <summary>
        /// How many systems the server holds before the late client joins.
        /// </summary>
        private const int LateJoinSystemCount = 50;
        /// <summary>
        /// The width of each late join system's label, in kilobytes.
        /// </summary>
        private const int LabelKilobytes = 64;
        /// <summary>
        /// How many times the world state's own size the server may send for a late join.
        /// </summary>
        private const double MaximumSentToStateRatio = 1.5d;
        /// <summary>
        /// The longest a late join may take, in seconds.
        /// </summary>
        private const float LateJoinSeconds = 40f;

        /// <summary>
        /// The numbers of the sequenced messages received, in arrival order, in four buckets: client to server reliable, client to server unreliable, server to client reliable and server to client unreliable.
        /// </summary>
        private readonly List<int>[] _receivedSequencedIndices = { new(), new(), new(), new() };

        /// <summary>
        /// How many sequenced messages arrived on a channel other than the one they were sent on.
        /// </summary>
        private int _sequencedChannelMismatchCount;

        /// <summary>
        /// The Unity frame the reliable burst arrived in, or -1 before it has.
        /// </summary>
        private int _burstArrivedFrame = -1;

        /// <summary>
        /// The Unity frame the unreliable probe arrived in, or -1 before it has.
        /// </summary>
        private int _probeArrivedFrame = -1;

        /// <summary>
        /// Whether the connecting-client validator lets the client in.
        /// </summary>
        private bool _isClientAllowed;

        /// <summary>
        /// Reliable and unreliable messages sent both ways between a client and its server each arrive on the channel they were sent on,
        /// the reliable ones in the order they were sent and the unreliable ones exactly once, for a remote client and for the host's local client.
        /// </summary>
        /// <param name="isHostLocalClient">True to run the client as the host's local client, false for a remote client.</param>
        /// <returns>The coroutine driving the case.</returns>
        [UnityTest]
        [Timeout(60000)]
        public IEnumerator Channels_SentBothWays_EachArrivesOnItsChannelAndReliableInOrder([Values(false, true)] bool isHostLocalClient)
        {
            UnityCoreManager serverCoreManager;
            UnityCoreManager clientCoreManager;
            Connection clientToServerConnection;
            Connection serverToClientConnection;

            if (isHostLocalClient)
            {
                serverCoreManager = NewPeer("Host", ProbeFreePort(), remoteAddress: null, out UnityTransportManager hostTransportManager);
                clientCoreManager = serverCoreManager;

                yield return WaitForTask(hostTransportManager.StartHostAsync());
                yield return WaitUntil(() => IsClientAuthenticated(serverCoreManager));

                Assert.IsTrue(IsClientAuthenticated(serverCoreManager), "The host's own client never authenticated.");
                Assert.IsTrue(serverCoreManager.CoreManager.TransportManager.TryGetServerConnection(out clientToServerConnection), "The host's client holds no server connection.");
                Assert.IsTrue(TryGetLocalClientConnection(serverCoreManager, (UnityTransportSockets)hostTransportManager.Transports[0], out serverToClientConnection), "The server does not report the host's client as its own.");
            }
            else
            {
                yield return StartServerAndRemoteClient(out serverCoreManager, out clientCoreManager, out UnityTransportManager _);

                Assert.IsTrue(clientCoreManager.CoreManager.TransportManager.TryGetServerConnection(out clientToServerConnection), "The client holds no server connection.");
                Assert.IsTrue(TryGetRemoteClientConnection(serverCoreManager, out serverToClientConnection), "The server holds no remote client.");
            }

            _sequencedChannelMismatchCount = 0;

            foreach (List<int> receivedIndices in _receivedSequencedIndices)
                receivedIndices.Clear();

            MessageManager serverMessageManager = serverCoreManager.CoreManager.MessageManager;
            MessageManager clientMessageManager = clientCoreManager.CoreManager.MessageManager;
            serverMessageManager.RegisterMessageHandler<UnityTransportPlayTestSequencedMessage>(OnSequencedMessageReceived);

            // A host's own client shares the server's message manager, so the one handler serves both directions.
            if (!isHostLocalClient)
                clientMessageManager.RegisterMessageHandler<UnityTransportPlayTestSequencedMessage>(OnSequencedMessageReceived);

            try
            {
                for (int i = 0; i < SequencedMessageCount; i++)
                {
                    clientToServerConnection.SendMessage(Channel.Reliable, new UnityTransportPlayTestSequencedMessage { Index = i, IsSentReliable = true });
                    clientToServerConnection.SendMessage(Channel.Unreliable, new UnityTransportPlayTestSequencedMessage { Index = i, IsSentReliable = false });
                    serverToClientConnection.SendMessage(Channel.Reliable, new UnityTransportPlayTestSequencedMessage { Index = i, IsSentReliable = true });
                    serverToClientConnection.SendMessage(Channel.Unreliable, new UnityTransportPlayTestSequencedMessage { Index = i, IsSentReliable = false });

                    if (i % SequencedMessagesPerFrame == SequencedMessagesPerFrame - 1)
                        yield return null;
                }

                yield return WaitUntil(AreSequencedBucketsFull);
            }
            finally
            {
                serverMessageManager.UnregisterMessageHandler<UnityTransportPlayTestSequencedMessage>(OnSequencedMessageReceived);

                if (!isHostLocalClient)
                    clientMessageManager.UnregisterMessageHandler<UnityTransportPlayTestSequencedMessage>(OnSequencedMessageReceived);
            }

            Assert.AreEqual(0, _sequencedChannelMismatchCount, "A message arrived on a channel other than the one it was sent on.");

            AssertSequencedDelivery(_receivedSequencedIndices[0], _receivedSequencedIndices[1], "client to server");
            AssertSequencedDelivery(_receivedSequencedIndices[2], _receivedSequencedIndices[3], "server to client");
        }

        /// <summary>
        /// An unreliable message sent behind a large reliable message still being fed to the driver arrives before it does, because
        /// unreliable sends skip the reliable backpressure queue and the per-flush reliable budget.
        /// </summary>
        /// <returns>The coroutine driving the case.</returns>
        [UnityTest]
        [Timeout(60000)]
        public IEnumerator UnreliableMessage_SentBehindAReliableBurst_ArrivesFirst()
        {
            yield return StartServerAndRemoteClient(out UnityCoreManager serverCoreManager, out UnityCoreManager clientCoreManager, out UnityTransportManager _);
            Assert.IsTrue(TryGetRemoteClientConnection(serverCoreManager, out Connection remoteClientConnection), "The server holds no remote client.");

            _burstArrivedFrame = -1;
            _probeArrivedFrame = -1;

            MessageManager clientMessageManager = clientCoreManager.CoreManager.MessageManager;
            clientMessageManager.RegisterMessageHandler<UnityTransportPlayTestBytes>(OnBurstReceived);
            clientMessageManager.RegisterMessageHandler<UnityTransportPlayTestText>(OnProbeReceived);

            try
            {
                remoteClientConnection.SendMessage(Channel.Reliable, new UnityTransportPlayTestBytes { Bytes = new(new byte[BurstBytes]) });

                // Two frames later, so the burst is already waiting in the send queue when the unreliable message is handed over.
                yield return null;
                yield return null;

                remoteClientConnection.SendMessage(Channel.Unreliable, new UnityTransportPlayTestText { Text = TickText });

                yield return WaitUntil(() => _burstArrivedFrame >= 0 && _probeArrivedFrame >= 0);
            }
            finally
            {
                clientMessageManager.UnregisterMessageHandler<UnityTransportPlayTestBytes>(OnBurstReceived);
                clientMessageManager.UnregisterMessageHandler<UnityTransportPlayTestText>(OnProbeReceived);
            }

            Assert.GreaterOrEqual(_burstArrivedFrame, 0, "The reliable burst never arrived.");
            Assert.GreaterOrEqual(_probeArrivedFrame, 0, "The unreliable message never arrived.");
            Assert.Less(_probeArrivedFrame, _burstArrivedFrame, "The unreliable message waited behind the reliable burst.");
            Assert.AreEqual(0, ((UnityTransportSockets)serverCoreManager.GetComponent<UnityTransportManager>().Transports[0]).FailedUnreliableSendCount, "The driver refused the unreliable message.");
        }

        /// <summary>
        /// A client the connecting-client validator refused joins once the validator lets it in on a later start, and is no longer reported as refused.
        /// </summary>
        /// <returns>The coroutine driving the case.</returns>
        [UnityTest]
        [Timeout(60000)]
        public IEnumerator RemoteClient_RefusedByTheConnectingClientValidator_JoinsOnceLetIn()
        {
            ushort port = ProbeFreePort();
            UnityCoreManager serverCoreManager = NewPeer("UdpServer", port, remoteAddress: null, out UnityTransportManager serverTransportManager);
            UnityCoreManager clientCoreManager = NewPeer("UdpClient", port, $"127.0.0.1:{port}", out UnityTransportManager clientTransportManager);

            yield return WaitForTask(serverTransportManager.EnsureAddedAsync());
            yield return WaitForTask(clientTransportManager.EnsureAddedAsync());

            UnityTransportSockets clientSockets = (UnityTransportSockets)clientTransportManager.Transports[0];
            ((UnityTransportSockets)serverTransportManager.Transports[0]).ConnectingClientValidator = OnConnectingClientValidatedByFlag;
            _isClientAllowed = false;

            yield return WaitForTask(serverTransportManager.StartServerAsync());
            yield return WaitForTask(clientTransportManager.StartClientAsync());
            yield return WaitUntil(() => clientSockets.IsLastConnectRejected);

            Assert.IsTrue(clientSockets.IsLastConnectRejected, "A connect the server refused was not reported as refused.");
            Assert.IsFalse(IsClientAuthenticated(clientCoreManager), "A client the validator refused joined.");
            Assert.IsFalse(TryGetRemoteClientConnection(serverCoreManager, out Connection _), "The server holds a client the validator refused.");

            _isClientAllowed = true;

            yield return WaitForTask(clientTransportManager.StartClientAsync());
            yield return WaitUntil(() => IsClientAuthenticated(clientCoreManager));

            Assert.IsTrue(IsClientAuthenticated(clientCoreManager), "The client never joined once the validator let it in.");
            Assert.IsFalse(clientSockets.IsLastConnectRejected, "A connect that opened was still reported as refused.");
        }

        /// <summary>
        /// A client joining a server that holds a world of wide values is sent little more than the state, so the per-flush reliable budget
        /// and the send queue neither stall the join nor resend what they hold back.
        /// </summary>
        /// <returns>The coroutine driving the case.</returns>
        [UnityTest]
        [Timeout(120000)]
        public IEnumerator LateJoin_OverWideValues_IsSentTheStateAboutOnce()
        {
            ushort port = ProbeFreePort();
            UnityCoreManager serverCoreManager = NewPeer("UdpServer", port, remoteAddress: null, out UnityTransportManager serverTransportManager);
            UnityCoreManager clientCoreManager = NewPeer("UdpClient", port, $"127.0.0.1:{port}", out UnityTransportManager clientTransportManager);
            CoreManager server = serverCoreManager.CoreManager;
            CoreManager client = clientCoreManager.CoreManager;

            yield return WaitForTask(serverTransportManager.StartServerAsync());
            yield return WaitUntil(() => server.TransportManager.IsServerStarted);
            Assert.IsTrue(server.TransportManager.IsServerStarted, "The server never started.");

            uint[] systemIds = new uint[LateJoinSystemCount];
            string[] labels = new string[LateJoinSystemCount];
            System.Random random = new(LabelKilobytes);
            char[] characters = new char[LabelKilobytes * 1024];

            for (int systemIndex = 0; systemIndex < LateJoinSystemCount; systemIndex++)
            {
                Assert.IsTrue(NetworkSystemPool.TryRent<NetworkSystem, UnityTransportPlayTestLargeLabelComponent>(server, out NetworkSystem serverSystem, canStartSystem: true), "The server could not start a system.");

                for (int characterIndex = 0; characterIndex < characters.Length; characterIndex++)
                    characters[characterIndex] = (char)random.Next('a', 'z' + 1);

                labels[systemIndex] = new(characters);
                Assert.IsTrue(serverSystem.TryGetComponent(out UnityTransportPlayTestLargeLabelComponent serverComponent), "The server's system holds no label component.");
                serverComponent.Label.Value = labels[systemIndex];
                systemIds[systemIndex] = serverSystem.Id;
            }

            yield return WaitSeconds(0.5f);

            long sentBytesBeforeJoin = server.TransportManager.TotalBytesSent;
            float joinStartedSeconds = Time.realtimeSinceStartup;

            yield return WaitForTask(clientTransportManager.StartClientAsync());
            yield return WaitUntil(() => CountLabelsHeld(client, systemIds, labels) == LateJoinSystemCount, LateJoinSeconds);

            int heldCount = CountLabelsHeld(client, systemIds, labels);
            long stateBytes = (long)LateJoinSystemCount * LabelKilobytes * 1024;
            long sentBytes = server.TransportManager.TotalBytesSent - sentBytesBeforeJoin;
            double sentToStateRatio = (double)sentBytes / stateBytes;
            string joinSummary = $"[{LateJoinSystemCount}] x [{LabelKilobytes}] KB: held [{heldCount}] after [{Time.realtimeSinceStartup - joinStartedSeconds:F1}] s, state [{stateBytes}] bytes, sent [{sentBytes}] ({sentToStateRatio:F2}x).";

            Debug.Log($"[{nameof(UnityTransportPlayTests)}] late join [{joinSummary}].");

            Assert.AreEqual(LateJoinSystemCount, heldCount, joinSummary);
            Assert.LessOrEqual(sentToStateRatio, MaximumSentToStateRatio, joinSummary);
        }

        /// <summary>
        /// The address and port launch arguments set the address a client dials and the port, in the same forms the settings take.
        /// </summary>
        [Test]
        public void LaunchArguments_SetTheAddressAndPort()
        {
            UnityTransportSockets unityTransportSockets = new();

            unityTransportSockets.ApplyCommandLineArguments(new CommandLineArguments(new[] { "game.exe", $"-{UnityTransportSockets.AddressArgument}", "203.0.113.7:7777", $"-{Transport.PortArgument}", "7778" }));

            Assert.AreEqual("203.0.113.7:7777", unityTransportSockets.RemoteAddress, "The address argument was not applied.");
            Assert.AreEqual(7778, unityTransportSockets.Configuration.ServerPort, "The port argument was not applied.");

            unityTransportSockets.ApplyCommandLineArguments(new CommandLineArguments(new[] { $"--{UnityTransportSockets.AddressArgument}=game.example.com" }));

            Assert.AreEqual("game.example.com", unityTransportSockets.RemoteAddress, "The address argument in its equals form was not applied.");
            Assert.AreEqual(7778, unityTransportSockets.Configuration.ServerPort, "An address argument changed the port.");
        }

        /// <summary>
        /// Records the index of a sequenced message in the bucket of its direction and channel, and counts it when it arrived on the wrong channel.
        /// </summary>
        /// <param name="messageContext">The context the message arrived in.</param>
        /// <param name="unityTransportPlayTestSequencedMessage">The message.</param>
        private void OnSequencedMessageReceived(in MessageContext messageContext, UnityTransportPlayTestSequencedMessage unityTransportPlayTestSequencedMessage)
        {
            Channel expectedChannel = unityTransportPlayTestSequencedMessage.IsSentReliable ? Channel.Reliable : Channel.Unreliable;

            if (messageContext.Channel != expectedChannel)
                _sequencedChannelMismatchCount++;

            int bucketIndex = (messageContext.IsSenderServer ? 2 : 0) + (unityTransportPlayTestSequencedMessage.IsSentReliable ? 0 : 1);
            _receivedSequencedIndices[bucketIndex].Add(unityTransportPlayTestSequencedMessage.Index);
        }

        /// <summary>
        /// Returns whether every sequenced bucket holds all the messages sent to it.
        /// </summary>
        /// <returns><see langword="true"/> once each of the four buckets holds <see cref="SequencedMessageCount"/> messages.</returns>
        private bool AreSequencedBucketsFull()
        {
            foreach (List<int> receivedIndices in _receivedSequencedIndices)
            {
                if (receivedIndices.Count < SequencedMessageCount)
                    return false;
            }

            return true;
        }

        /// <summary>
        /// Records the frame the reliable burst arrived in, then returns its pooled array.
        /// </summary>
        /// <param name="messageContext">The context the message arrived in.</param>
        /// <param name="unityTransportPlayTestBytes">The message.</param>
        private void OnBurstReceived(in MessageContext messageContext, UnityTransportPlayTestBytes unityTransportPlayTestBytes)
        {
            _burstArrivedFrame = Time.frameCount;

            if (messageContext.IsDeserialized && unityTransportPlayTestBytes.Bytes.Array is not null)
                CodeBoost.Performance.TrackedArrayPool<byte>.Return(unityTransportPlayTestBytes.Bytes.Array, clearArray: false);
        }

        /// <summary>
        /// Records the frame the unreliable probe arrived in.
        /// </summary>
        /// <param name="messageContext">The context the message arrived in.</param>
        /// <param name="unityTransportPlayTestText">The message.</param>
        private void OnProbeReceived(in MessageContext messageContext, UnityTransportPlayTestText unityTransportPlayTestText) => _probeArrivedFrame = Time.frameCount;

        /// <summary>
        /// Lets a connecting client in only once the case allows it.
        /// </summary>
        /// <param name="remoteAddress">Where the client connected from.</param>
        /// <param name="connectPayload">The bytes the client sent with its request to connect.</param>
        /// <returns><see langword="true"/> to let the client in.</returns>
        private bool OnConnectingClientValidatedByFlag(string remoteAddress, ReadOnlySpan<byte> connectPayload) => _isClientAllowed;

        /// <summary>
        /// Counts the systems a client holds with the server's label, resolving each by Id on every read.
        /// </summary>
        /// <param name="client">The client peer.</param>
        /// <param name="systemIds">The server's systems.</param>
        /// <param name="labels">Each system's label.</param>
        /// <returns>How many systems the client holds with the right label.</returns>
        private static int CountLabelsHeld(CoreManager client, uint[] systemIds, string[] labels)
        {
            int heldCount = 0;

            for (int systemIndex = 0; systemIndex < systemIds.Length; systemIndex++)
            {
                if (client.SystemManager.TryGetSystemReference(systemIds[systemIndex], out NetworkSystem clientSystem) && clientSystem.TryGetComponent(out UnityTransportPlayTestLargeLabelComponent clientComponent) && clientComponent.Label.Value == labels[systemIndex])
                    heldCount++;
            }

            return heldCount;
        }

        /// <summary>
        /// Asserts that the reliable messages of one direction arrived in the order sent, and that its unreliable ones all arrived once.
        /// </summary>
        /// <param name="reliableIndices">The indices of the reliable messages, in arrival order.</param>
        /// <param name="unreliableIndices">The indices of the unreliable messages, in arrival order.</param>
        /// <param name="direction">The name of the direction, for the failure messages.</param>
        private static void AssertSequencedDelivery(List<int> reliableIndices, List<int> unreliableIndices, string direction)
        {
            Assert.AreEqual(SequencedMessageCount, reliableIndices.Count, $"The {direction} reliable messages did not all arrive.");

            for (int i = 0; i < reliableIndices.Count; i++)
                Assert.AreEqual(i, reliableIndices[i], $"The {direction} reliable message at position [{i}] arrived out of order.");

            Assert.AreEqual(SequencedMessageCount, unreliableIndices.Count, $"The {direction} unreliable messages did not all arrive exactly once.");

            HashSet<int> distinctIndices = new();

            foreach (int unreliableIndex in unreliableIndices)
            {
                Assert.That(unreliableIndex, Is.InRange(0, SequencedMessageCount - 1), $"A {direction} unreliable message carried an index outside the sent range.");
                distinctIndices.Add(unreliableIndex);
            }

            Assert.AreEqual(SequencedMessageCount, distinctIndices.Count, $"A {direction} unreliable message arrived more than once.");
        }
    }

    /// <summary>
    /// A numbered message a play mode test sends in both directions on both channels, to check order and the channel it arrives on.
    /// </summary>
    [NetworkType]
    public struct UnityTransportPlayTestSequencedMessage : IMessage
    {
        /// <inheritdoc/>
        public bool IsAuthenticationRequired => true;

        /// <summary>
        /// The position of the message among those sent in its direction and channel.
        /// </summary>
        public int Index;
        /// <summary>
        /// Whether the message was sent on the reliable channel, rather than the unreliable one.
        /// </summary>
        public bool IsSentReliable;
    }

    /// <summary>
    /// A component holding one wide string, so a world of these is far wider than a single flush of a link.
    /// </summary>
    public partial class UnityTransportPlayTestLargeLabelComponent : NetworkComponent
    {
        /// <summary>
        /// The string, many kilobytes wide in the cases that use it.
        /// </summary>
        public readonly NetworkMember<string> Label = new();
    }
}
#endif
