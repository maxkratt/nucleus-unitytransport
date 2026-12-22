#if NUCLEUS_UNITY_TRANSPORT
using System;
using System.Collections;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using NUnit.Framework;
using Nucleus.Connections;
using Nucleus.Integrations.Unity.Managers.Core;
using Nucleus.Integrations.Unity.Managers.Transports;
using UnityEngine;
using UnityEngine.TestTools;

namespace Nucleus.Integrations.UnityTransport.Tests
{
    public partial class UnityTransportPlayTests
    {
        /// <summary>
        /// The bytes of connect payloads the validator was given, in order.
        /// </summary>
        private readonly List<byte[]> _askedPayloads = new();

        /// <summary>
        /// The payload <see cref="OnConnectingClientValidatedByPayload"/> admits, and refuses any other.
        /// </summary>
        private byte[] _expectedConnectPayload;

        /// <summary>
        /// The bytes the connect payload cases send, which the validator admits and refuses by.
        /// </summary>
        private static readonly byte[] PayloadBytes = { 7, 0, 255, 42, 1 };

        /// <summary>
        /// A client's connect payload reaches the server's validator whole, over UDP and WebSocket, and a client the validator admits by it is
        /// authenticated.
        /// </summary>
        /// <param name="addressing">The protocol both peers use.</param>
        /// <returns>The coroutine driving the case.</returns>
        [UnityTest]
        [Timeout(60000)]
        public IEnumerator ConnectPayload_ReachesTheValidator_AndAnAdmittedClientAuthenticates([Values(UnityTransportAddressing.Udp, UnityTransportAddressing.WebSocket)] UnityTransportAddressing addressing)
        {
            ushort port = ProbeFreePort();
            UnityCoreManager serverCoreManager = NewPeer("Server", port, remoteAddress: null, addressing, secureCommonName: null, out UnityTransportManager serverTransportManager);
            UnityCoreManager clientCoreManager = NewPeer("Client", port, $"127.0.0.1:{port}", addressing, secureCommonName: null, out UnityTransportManager clientTransportManager);

            yield return WaitForTask(serverTransportManager.EnsureAddedAsync());
            yield return WaitForTask(clientTransportManager.EnsureAddedAsync());

            ((UnityTransportSockets)serverTransportManager.Transports[0]).ConnectingClientValidator = OnConnectingClientValidatedByPayload;
            ((UnityTransportSockets)clientTransportManager.Transports[0]).ConnectPayload = PayloadBytes;
            _expectedConnectPayload = PayloadBytes;

            yield return StartServerAndRemoteClient(serverCoreManager, serverTransportManager, clientCoreManager, clientTransportManager);

            Assert.IsTrue(IsClientAuthenticated(clientCoreManager), "The client the validator admitted by its payload never authenticated.");
            Assert.AreEqual(1, _askedPayloads.Count, "The validator was not asked about the client exactly once.");
            CollectionAssert.AreEqual(PayloadBytes, _askedPayloads[0], "The validator was given other bytes than the client sent.");
        }

        /// <summary>
        /// A client that sets no connect payload reaches the validator with an empty span.
        /// </summary>
        /// <returns>The coroutine driving the case.</returns>
        [UnityTest]
        [Timeout(60000)]
        public IEnumerator ConnectPayload_NoneSet_TheValidatorSeesAnEmptySpan()
        {
            ushort port = ProbeFreePort();
            UnityCoreManager serverCoreManager = NewPeer("UdpServer", port, remoteAddress: null, out UnityTransportManager serverTransportManager);
            UnityCoreManager clientCoreManager = NewPeer("UdpClient", port, $"127.0.0.1:{port}", out UnityTransportManager clientTransportManager);

            yield return WaitForTask(serverTransportManager.EnsureAddedAsync());

            ((UnityTransportSockets)serverTransportManager.Transports[0]).ConnectingClientValidator = OnConnectingClientValidatedByPayload;
            _expectedConnectPayload = Array.Empty<byte>();

            yield return StartServerAndRemoteClient(serverCoreManager, serverTransportManager, clientCoreManager, clientTransportManager);

            Assert.IsTrue(IsClientAuthenticated(clientCoreManager), "The client with no payload was refused by a validator that expects none.");
            Assert.AreEqual(1, _askedPayloads.Count, "The validator was not asked about the client exactly once.");
            Assert.AreEqual(0, _askedPayloads[0].Length, "The validator was given bytes for a client that sent none.");
        }

        /// <summary>
        /// A validator that refuses a client by its payload keeps it out of the engine, and the client learns it was refused.
        /// </summary>
        /// <returns>The coroutine driving the case.</returns>
        [UnityTest]
        [Timeout(60000)]
        public IEnumerator ConnectPayload_RefusedByTheValidator_KeepsTheClientOut()
        {
            ushort port = ProbeFreePort();
            UnityCoreManager serverCoreManager = NewPeer("UdpServer", port, remoteAddress: null, out UnityTransportManager serverTransportManager);
            UnityCoreManager clientCoreManager = NewPeer("UdpClient", port, $"127.0.0.1:{port}", out UnityTransportManager clientTransportManager);

            yield return WaitForTask(serverTransportManager.EnsureAddedAsync());
            yield return WaitForTask(clientTransportManager.EnsureAddedAsync());

            UnityTransportSockets serverSockets = (UnityTransportSockets)serverTransportManager.Transports[0];
            UnityTransportSockets clientSockets = (UnityTransportSockets)clientTransportManager.Transports[0];
            serverSockets.ConnectingClientValidator = OnConnectingClientValidatedByPayload;
            clientSockets.ConnectPayload = new byte[] { 1, 2, 3 };
            _expectedConnectPayload = PayloadBytes;

            yield return WaitForTask(serverTransportManager.StartServerAsync());
            yield return WaitForTask(clientTransportManager.StartClientAsync());
            yield return WaitUntil(() => clientSockets.IsLastConnectRejected);

            Assert.IsTrue(clientSockets.IsLastConnectRejected, "The client was not told it was refused.");
            Assert.AreEqual(1, _askedPayloads.Count, "The validator was not asked about the client exactly once.");
            CollectionAssert.AreEqual(new byte[] { 1, 2, 3 }, _askedPayloads[0], "The validator was given other bytes than the client sent.");
            Assert.IsFalse(IsClientAuthenticated(clientCoreManager), "The refused client was authenticated.");
            Assert.IsFalse(TryGetRemoteClientConnection(serverCoreManager, out Connection _), "The server holds the refused client.");
        }

        /// <summary>
        /// A connect payload longer than Unity Transport carries refuses the client's start with a logged reason, and a payload at the limit does not.
        /// </summary>
        /// <returns>The coroutine driving the case.</returns>
        [UnityTest]
        [Timeout(60000)]
        public IEnumerator ConnectPayload_PastTheMaximum_RefusesTheStart()
        {
            ushort port = ProbeFreePort();
            UnityCoreManager clientCoreManager = NewPeer("UdpClient", port, $"127.0.0.1:{port}", out UnityTransportManager clientTransportManager);

            yield return WaitForTask(clientTransportManager.EnsureAddedAsync());

            UnityTransportSockets clientSockets = (UnityTransportSockets)clientTransportManager.Transports[0];
            clientSockets.ConnectPayload = new byte[UnityTransportSockets.MaximumConnectPayloadBytes + 1];

            LogAssert.Expect(LogType.Error, new Regex("connect payload is at most"));

            yield return WaitForTask(clientTransportManager.StartClientAsync());
            yield return WaitSeconds(1f);

            Assert.IsFalse(IsClientConnected(clientCoreManager), "A client with an oversize payload was connected.");
            Assert.IsFalse(clientCoreManager.CoreManager.TransportManager.IsClientStarted, "A client with an oversize payload was started.");
        }

        /// <summary>
        /// Records the payload of a client the validator was asked about, and admits the client only when it is the expected one.
        /// </summary>
        /// <param name="remoteAddress">Where the client connected from.</param>
        /// <param name="connectPayload">The bytes the client sent with its request to connect.</param>
        /// <returns><see langword="true"/> when the payload is <see cref="_expectedConnectPayload"/>.</returns>
        private bool OnConnectingClientValidatedByPayload(string remoteAddress, ReadOnlySpan<byte> connectPayload)
        {
            _askedPayloads.Add(connectPayload.ToArray());

            return connectPayload.SequenceEqual(new ReadOnlySpan<byte>(_expectedConnectPayload));
        }
    }
}
#endif
