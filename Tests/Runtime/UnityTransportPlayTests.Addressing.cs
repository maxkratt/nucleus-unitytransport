#if NUCLEUS_UNITY_TRANSPORT
using System.Collections;
using System.Text.RegularExpressions;
using NUnit.Framework;
using UnityEngine.TestTools;
using Nucleus.Integrations.Unity.Managers.Core;
using Nucleus.Integrations.Unity.Managers.Transports;

namespace Nucleus.Integrations.UnityTransport.Tests
{
    public partial class UnityTransportPlayTests
    {
        /// <summary>
        /// The address the connecting-client validator was given by <see cref="OnConnectingClientValidatedByAddress"/>.
        /// </summary>
        private string _askedRemoteAddress;

        /// <summary>
        /// An IPv6 address reaches the connecting-client validator without the brackets Unity Transport prints around it.
        /// </summary>
        /// <param name="printedAddress">The address as Unity Transport prints it.</param>
        /// <param name="expectedAddress">The address as the validator is documented to receive it.</param>
        [TestCase("[2001:db8::7]", "2001:db8::7")]
        [TestCase("[::1]", "::1")]
        [TestCase("[0000:0000:0000:0000:0000:0000:0000:0001]", "::1")]
        [TestCase("203.0.113.7", "203.0.113.7")]
        public void GetBareAddress_Printed_ParsesAsAnIpAddress(string printedAddress, string expectedAddress)
        {
            string bareAddress = UnityTransportDriverIO.GetBareAddress(printedAddress);

            Assert.AreEqual(expectedAddress, bareAddress, "The address kept its brackets or lost characters.");
            Assert.IsTrue(System.Net.IPAddress.TryParse(bareAddress, out _), "The address does not parse.");
        }

        /// <summary>
        /// A client reaching a server over IPv6 loopback reaches the validator as <c>::1</c>.
        /// </summary>
        /// <returns>The coroutine driving the case.</returns>
        [UnityTest]
        [Timeout(60000)]
        public IEnumerator RemoteAddress_Ipv6Loopback_ReachesTheValidatorWithoutBrackets()
        {
            ushort port = ProbeFreePort();
            UnityCoreManager serverCoreManager = NewPeer("UdpServer", port, remoteAddress: null, out UnityTransportManager serverTransportManager);
            UnityCoreManager clientCoreManager = NewPeer("UdpClient", port, $"[::1]:{port}", out UnityTransportManager clientTransportManager);

            yield return WaitForTask(serverTransportManager.EnsureAddedAsync());

            UnityTransportSockets serverSockets = (UnityTransportSockets)serverTransportManager.Transports[0];
            serverSockets.TrySetBindAddress("::");
            serverSockets.ConnectingClientValidator = OnConnectingClientValidatedByAddress;

            yield return StartServerAndRemoteClient(serverCoreManager, serverTransportManager, clientCoreManager, clientTransportManager);

            Assert.AreEqual("::1", _askedRemoteAddress, "The validator was not given the bare IPv6 address.");
        }

        /// <summary>
        /// A WebSocket path longer than Unity Transport stores refuses the server's start with a logged reason.
        /// </summary>
        /// <returns>The coroutine driving the case.</returns>
        [UnityTest]
        [Timeout(60000)]
        public IEnumerator WebSocketPath_PastTheCapacity_RefusesTheStart()
        {
            UnityCoreManager serverCoreManager = NewPeer("WebSocketServer", ProbeFreePort(), remoteAddress: null, UnityTransportAddressing.WebSocket, secureCommonName: null, out UnityTransportManager serverTransportManager);

            yield return WaitForTask(serverTransportManager.EnsureAddedAsync());

            ((UnityTransportSockets)serverTransportManager.Transports[0]).WebSocketPath = $"/{new string('a', 200)}";

            LogAssert.Expect(UnityEngine.LogType.Error, new Regex("Unity Transport keeps at most"));

            yield return WaitForTask(serverTransportManager.StartServerAsync());

            Assert.IsFalse(serverCoreManager.CoreManager.TransportManager.IsServerStarted, "A server with an oversize WebSocket path was started.");
        }

        /// <summary>
        /// Records the address of the client the validator was asked about, and admits it.
        /// </summary>
        /// <param name="remoteAddress">Where the client connected from.</param>
        /// <param name="connectPayload">The bytes the client sent with its request to connect.</param>
        /// <returns>Always <see langword="true"/>.</returns>
        private bool OnConnectingClientValidatedByAddress(string remoteAddress, System.ReadOnlySpan<byte> connectPayload)
        {
            _askedRemoteAddress = remoteAddress;

            return true;
        }
    }
}
#endif
