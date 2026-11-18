#if NUCLEUS_UNITY_TRANSPORT
using System;
using CodeBoost.Logging;
using CodeBoost.Performance;
using Unity.Collections;
using Unity.Networking.Transport;
using Unity.Networking.Transport.Error;

namespace Nucleus.Integrations.UnityTransport
{
    /// <summary>
    /// The driver calls both sockets make the same way: sending a payload, copying one out of a received event, and reading an address.
    /// </summary>
    internal static class UnityTransportDriverIO
    {
        /// <summary>
        /// The longest host name a DNS name can be, in characters.
        /// </summary>
        private const int MaximumHostNameLength = 253;

        /// <summary>
        /// Sends one payload on a pipeline as one packet.
        /// </summary>
        /// <param name="driver">The driver to send through, updated this frame.</param>
        /// <param name="pipeline">The pipeline to send on.</param>
        /// <param name="networkConnection">The connection to send to.</param>
        /// <param name="payload">The bytes to send, copied into the driver's buffer.</param>
        /// <param name="isReliable">True when the payload rides the reliable channel, whose refusals are logged.</param>
        /// <returns><see langword="true"/> when the driver took the payload.</returns>
        internal static bool TrySend(ref NetworkDriver driver, NetworkPipeline pipeline, NetworkConnection networkConnection, ArraySegment<byte> payload, bool isReliable)
        {
            int statusCode = driver.BeginSend(pipeline, networkConnection, out DataStreamWriter writer, payload.Count);

            if (statusCode == (int)StatusCode.Success)
            {
                if (writer.WriteBytes(new Span<byte>(payload.Array, payload.Offset, payload.Count)))
                {
                    statusCode = driver.EndSend(writer);

                    if (statusCode >= 0)
                        return true;
                }
                else
                {
                    driver.AbortSend(writer);
                    statusCode = (int)StatusCode.NetworkPacketOverflow;
                }
            }

            if (isReliable)
                Logger<UnityTransportSockets>.LogError($"Unity Transport refused a reliable packet of [{payload.Count}] bytes: [{(StatusCode)statusCode}].");

            return false;
        }

        /// <summary>
        /// Copies a received payload into an array rented from <see cref="TrackedArrayPool{T0}"/>.
        /// </summary>
        /// <param name="reader">The reader of a data event.</param>
        /// <returns>The payload, which the packet it is handed to owns.</returns>
        internal static ArraySegment<byte> CopyPayload(ref DataStreamReader reader)
        {
            int payloadBytes = reader.Length;
            byte[] payload = TrackedArrayPool<byte>.Rent(payloadBytes);
            reader.ReadBytes(new Span<byte>(payload, 0, payloadBytes));

            return new(payload, 0, payloadBytes);
        }

        /// <summary>
        /// Reads an IPv4 or IPv6 address, or a host name, with or without a port.
        /// </summary>
        /// <param name="text">The address, such as <c>203.0.113.7</c>, <c>203.0.113.7:7777</c>, <c>2001:db8::7</c>, <c>[2001:db8::7]:7777</c> or <c>game.example.com:7777</c>. <c>localhost</c> is the IPv4 loopback, and empty or <see langword="null"/> is every IPv4 interface.</param>
        /// <param name="defaultPort">The port used when <paramref name="text"/> names none.</param>
        /// <param name="endpoint">The endpoint read, or <c>default</c> when <paramref name="text"/> was a host name.</param>
        /// <param name="hostName">The host name when <paramref name="text"/> was one, which the driver looks up, otherwise <see langword="null"/>.</param>
        /// <param name="port">The port read, or <paramref name="defaultPort"/>.</param>
        /// <param name="isPortForced">True to use <paramref name="defaultPort"/> even when <paramref name="text"/> names a port.</param>
        /// <returns><see langword="true"/> when <paramref name="text"/> was an address or a plausible host name.</returns>
        internal static bool TryParseEndpoint(string text, ushort defaultPort, out NetworkEndpoint endpoint, out string hostName, out ushort port, bool isPortForced)
        {
            endpoint = default;
            hostName = null;
            port = defaultPort;

            if (string.IsNullOrWhiteSpace(text))
            {
                endpoint = NetworkEndpoint.AnyIpv4.WithPort(defaultPort);

                return true;
            }

            text = text.Trim();

            string hostText = text;
            string portText = null;
            int separatorIndex = text.IndexOf(':');

            // An IPv6 address carries colons of its own, so its port is written after brackets: [2001:db8::7]:7777.
            if (text[0] == '[')
            {
                int closeIndex = text.IndexOf(']');

                if (closeIndex < 0)
                    return false;

                hostText = text.Substring(1, closeIndex - 1);

                if (closeIndex + 1 < text.Length)
                {
                    if (text[closeIndex + 1] != ':')
                        return false;

                    portText = text.Substring(closeIndex + 2);
                }
            }
            else if (separatorIndex >= 0 && separatorIndex == text.LastIndexOf(':'))
            {
                hostText = text.Substring(0, separatorIndex);
                portText = text.Substring(separatorIndex + 1);
            }

            if (portText is not null)
            {
                if (!ushort.TryParse(portText, out ushort parsedPort))
                    return false;

                if (!isPortForced)
                    port = parsedPort;
            }

            if (string.Equals(hostText, UnityTransportSockets.LocalhostText, StringComparison.OrdinalIgnoreCase))
            {
                endpoint = NetworkEndpoint.LoopbackIpv4.WithPort(port);

                return true;
            }

            if (NetworkEndpoint.TryParse(hostText, port, out endpoint))
                return true;

            // Colons belong to IPv6 addresses only, so text with them that is none is not a host name either.
            if (hostText.Length is 0 or > MaximumHostNameLength || hostText.IndexOf(':') >= 0)
                return false;

            hostName = hostText;

            return true;
        }
    }
}
#endif
