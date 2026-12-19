#if NUCLEUS_UNITY_TRANSPORT
using System.Collections;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using NUnit.Framework;
using Nucleus.Connections;
using Nucleus.Integrations.Unity.Managers.Core;
using Nucleus.Integrations.Unity.Managers.Transports;
using Nucleus.Managers.Messages;
using Nucleus.Packets;
using Nucleus.Transports;
using Unity.Networking.Transport.Error;
using UnityEngine;
using UnityEngine.TestTools;

namespace Nucleus.Integrations.UnityTransport.Tests
{
    public partial class UnityTransportPlayTests
    {
        /// <summary>
        /// The size of each unreliable message the refusal case sends, in bytes, which the engine splits into several packets.
        /// </summary>
        private const int UnreliableRefusalMessageBytes = 4000;
        /// <summary>
        /// How many unreliable messages the refusal case sends in one frame, enough packets to pass a server's send queue.
        /// </summary>
        private const int UnreliableRefusalMessageCount = 600;

        /// <summary>
        /// What the case's handler heard of each <see cref="UnityTransportSockets.SendFailed"/>, in order.
        /// </summary>
        private readonly List<SendFailedCall> _sendFailedCalls = new();

        /// <summary>
        /// Unreliable packets sent past the driver's send queue are dropped, and each drop is counted and raised with the connection and the
        /// reason, from whichever half sent it.
        /// </summary>
        /// <param name="isClientSending">True for a client sending to the server, false for a server sending to a client.</param>
        /// <returns>The coroutine driving the case.</returns>
        [UnityTest]
        [Timeout(60000)]
        public IEnumerator SendFailed_UnreliableSendsPastTheQueue_AreRaisedAndCounted([Values(false, true)] bool isClientSending)
        {
            yield return StartServerAndRemoteClient(out UnityCoreManager serverCoreManager, out UnityCoreManager clientCoreManager, out UnityTransportManager clientTransportManager);
            Assert.IsTrue(TryGetRemoteClientConnection(serverCoreManager, out Connection remoteClientConnection), "The server holds no remote client.");
            Assert.IsTrue(clientCoreManager.CoreManager.TransportManager.TryGetServerConnection(out Connection serverConnection), "The client holds no server connection.");

            UnityTransportSockets senderSockets = (UnityTransportSockets)(isClientSending ? clientTransportManager : serverCoreManager.GetComponent<UnityTransportManager>()).Transports[0];
            Connection senderConnection = isClientSending ? serverConnection : remoteClientConnection;
            senderSockets.SendFailed += OnSendFailed;

            try
            {
                for (int i = 0; i < UnreliableRefusalMessageCount; i++)
                    senderConnection.SendMessage(Channel.Unreliable, NewBytesMessage(i, UnreliableRefusalMessageBytes));

                yield return null;
            }
            finally
            {
                senderSockets.SendFailed -= OnSendFailed;
            }

            Assert.Greater(_sendFailedCalls.Count, 0, "No unreliable send was refused, so the burst never filled the queue.");
            Assert.AreEqual(_sendFailedCalls.Count, senderSockets.FailedUnreliableSendCount, "The refusals were not counted exactly as often as they were raised.");
            Assert.AreEqual(0, senderSockets.FailedReliableSendCount, "An unreliable refusal was counted as a reliable one.");

            foreach (SendFailedCall sendFailedCall in _sendFailedCalls)
            {
                Assert.AreEqual(isClientSending ? NetworkRole.Client : NetworkRole.Server, sendFailedCall.NetworkRole, "The refusal named the wrong half.");
                Assert.AreSame(senderConnection, sendFailedCall.Connection, "The refusal named the wrong Connection.");
                Assert.AreEqual(Channel.Unreliable, sendFailedCall.Channel, "The refusal named the wrong channel.");
                Assert.AreEqual(StatusCode.NetworkSendQueueFull, sendFailedCall.StatusCode, "The refusal named the wrong reason.");
            }

            Assert.IsTrue(IsClientConnected(clientCoreManager), "A refused unreliable send closed the link.");
        }

        /// <summary>
        /// A reliable packet the driver refuses, here by the queue of waiting bytes passing its cap, closes the link and is raised and
        /// counted exactly once.
        /// </summary>
        /// <param name="isClientSending">True for a client that sends too much to the server, false for a server that sends too much to a client.</param>
        /// <returns>The coroutine driving the case.</returns>
        [UnityTest]
        [Timeout(60000)]
        public IEnumerator SendFailed_ReliableRefusalThatClosesTheLink_IsRaisedAndCountedOnce([Values(false, true)] bool isClientSending)
        {
            yield return StartServerAndRemoteClient(out UnityCoreManager serverCoreManager, out UnityCoreManager clientCoreManager, out UnityTransportManager clientTransportManager);
            Assert.IsTrue(TryGetRemoteClientConnection(serverCoreManager, out Connection remoteClientConnection), "The server holds no remote client.");
            Assert.IsTrue(clientCoreManager.CoreManager.TransportManager.TryGetServerConnection(out Connection serverConnection), "The client holds no server connection.");

            UnityTransportSockets senderSockets = (UnityTransportSockets)(isClientSending ? clientTransportManager : serverCoreManager.GetComponent<UnityTransportManager>()).Transports[0];
            Connection senderConnection = isClientSending ? serverConnection : remoteClientConnection;
            senderSockets.MaximumQueuedReliableBytes = QueueCapBytes;
            senderSockets.SendFailed += OnSendFailed;

            MessageManager serverMessageManager = serverCoreManager.CoreManager.MessageManager;
            MessageManager clientMessageManager = clientCoreManager.CoreManager.MessageManager;
            serverMessageManager.RegisterMessageHandler<UnityTransportPlayTestBytes>(OnServerBytesReceived);
            clientMessageManager.RegisterMessageHandler<UnityTransportPlayTestBytes>(OnClientBytesReceived);
            LogAssert.Expect(LogType.Error, new Regex("past the cap"));

            try
            {
                senderConnection.SendMessage(Channel.Reliable, NewBytesMessage(0, QueueOverCapMessageBytes));

                yield return WaitUntil(() => !IsClientConnected(clientCoreManager) && !TryGetRemoteClientConnection(serverCoreManager, out Connection _));
            }
            finally
            {
                senderSockets.SendFailed -= OnSendFailed;
                serverMessageManager.UnregisterMessageHandler<UnityTransportPlayTestBytes>(OnServerBytesReceived);
                clientMessageManager.UnregisterMessageHandler<UnityTransportPlayTestBytes>(OnClientBytesReceived);
            }

            Assert.AreEqual(1, _sendFailedCalls.Count, "The refusal was not raised exactly once.");
            Assert.AreEqual(1, senderSockets.FailedReliableSendCount, "The refusal was not counted exactly once.");
            Assert.AreEqual(0, senderSockets.FailedUnreliableSendCount, "A reliable refusal was counted as an unreliable one.");
            Assert.AreEqual(isClientSending ? NetworkRole.Client : NetworkRole.Server, _sendFailedCalls[0].NetworkRole, "The refusal named the wrong half.");
            Assert.AreSame(senderConnection, _sendFailedCalls[0].Connection, "The refusal named the wrong Connection.");
            Assert.AreEqual(Channel.Reliable, _sendFailedCalls[0].Channel, "The refusal named the wrong channel.");
            Assert.AreEqual(StatusCode.NetworkSendQueueFull, _sendFailedCalls[0].StatusCode, "The refusal named the wrong reason.");
        }

        /// <summary>
        /// Reliable packets that wait behind a full window are queued, not refused: nothing is raised or counted while they all arrive.
        /// </summary>
        /// <param name="isClientSending">True to send from the client to the server, false to send from the server to the client.</param>
        /// <returns>The coroutine driving the case.</returns>
        [UnityTest]
        [Timeout(60000)]
        public IEnumerator SendFailed_ReliableBurstQueuedByBackpressure_RaisesNothing([Values(false, true)] bool isClientSending)
        {
            yield return StartServerAndRemoteClient(out UnityCoreManager serverCoreManager, out UnityCoreManager clientCoreManager, out UnityTransportManager clientTransportManager);
            Assert.IsTrue(TryGetRemoteClientConnection(serverCoreManager, out Connection remoteClientConnection), "The server holds no remote client.");
            Assert.IsTrue(clientCoreManager.CoreManager.TransportManager.TryGetServerConnection(out Connection serverConnection), "The client holds no server connection.");

            UnityCoreManager receiverCoreManager = isClientSending ? serverCoreManager : clientCoreManager;
            UnityTransportSockets senderSockets = (UnityTransportSockets)(isClientSending ? clientTransportManager : serverCoreManager.GetComponent<UnityTransportManager>()).Transports[0];
            Connection senderConnection = isClientSending ? serverConnection : remoteClientConnection;
            List<int> receivedSequences = isClientSending ? _serverReceivedSequences : _clientReceivedSequences;
            MessageManager receiverMessageManager = receiverCoreManager.CoreManager.MessageManager;
            senderSockets.SendFailed += OnSendFailed;

            if (isClientSending)
                receiverMessageManager.RegisterMessageHandler<UnityTransportPlayTestBytes>(OnServerBytesReceived);
            else
                receiverMessageManager.RegisterMessageHandler<UnityTransportPlayTestBytes>(OnClientBytesReceived);

            try
            {
                for (int i = 0; i < BurstMessageCount; i++)
                    senderConnection.SendMessage(Channel.Reliable, NewBytesMessage(i, BurstMessageBytes));

                yield return SendTicksUntil(senderConnection, () => receivedSequences.Count >= BurstMessageCount, MaximumWaitSeconds);
            }
            finally
            {
                senderSockets.SendFailed -= OnSendFailed;

                if (isClientSending)
                    receiverMessageManager.UnregisterMessageHandler<UnityTransportPlayTestBytes>(OnServerBytesReceived);
                else
                    receiverMessageManager.UnregisterMessageHandler<UnityTransportPlayTestBytes>(OnClientBytesReceived);
            }

            Assert.AreEqual(BurstMessageCount, receivedSequences.Count, "Not every message of the burst arrived.");
            Assert.AreEqual(0, _sendFailedCalls.Count, "A packet that was only queued raised a refusal.");
            Assert.AreEqual(0, senderSockets.FailedReliableSendCount, "A packet that was only queued was counted as refused.");
            Assert.IsTrue(IsClientConnected(clientCoreManager), "The link dropped during the burst.");
        }

        /// <summary>
        /// Records one refusal the transport raised.
        /// </summary>
        /// <param name="networkRole">Which half was sending.</param>
        /// <param name="connection">Who the packet was for.</param>
        /// <param name="channel">The channel it was sent on.</param>
        /// <param name="statusCode">Unity Transport's reason.</param>
        private void OnSendFailed(NetworkRole networkRole, Connection connection, Channel channel, StatusCode statusCode) => _sendFailedCalls.Add(new(networkRole, connection, channel, statusCode));

        /// <summary>
        /// One refusal as <see cref="UnityTransportSockets.SendFailed"/> raised it.
        /// </summary>
        private readonly struct SendFailedCall
        {
            /// <summary>
            /// Which half of the transport was sending.
            /// </summary>
            public readonly NetworkRole NetworkRole;
            /// <summary>
            /// Who the packet was for.
            /// </summary>
            public readonly Connection Connection;
            /// <summary>
            /// The channel the packet was sent on.
            /// </summary>
            public readonly Channel Channel;
            /// <summary>
            /// Unity Transport's reason for refusing it.
            /// </summary>
            public readonly StatusCode StatusCode;

            /// <summary>
            /// Creates a new instance.
            /// </summary>
            /// <param name="networkRole">Which half was sending.</param>
            /// <param name="connection">Who the packet was for.</param>
            /// <param name="channel">The channel it was sent on.</param>
            /// <param name="statusCode">Unity Transport's reason.</param>
            public SendFailedCall(NetworkRole networkRole, Connection connection, Channel channel, StatusCode statusCode)
            {
                NetworkRole = networkRole;
                Connection = connection;
                Channel = channel;
                StatusCode = statusCode;
            }
        }
    }
}
#endif
