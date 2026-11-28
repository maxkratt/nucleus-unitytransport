#if NUCLEUS_UNITY_TRANSPORT
using System;
using System.Collections.Generic;
using CodeBoost.Performance;
using Unity.Collections;
using Unity.Networking.Transport;
using Unity.Networking.Transport.Error;

namespace Nucleus.Integrations.UnityTransport
{
    /// <summary>
    /// The driver calls both sockets make the same way: sending an unreliable payload, reading reliable pieces, copying a payload out of a received event, and reading an address.
    /// </summary>
    internal static class UnityTransportDriverIO
    {
        /// <summary>
        /// The bytes a reliable packet's header adds, which hold <see cref="MorePiecesFlag"/>.
        /// </summary>
        internal const int ReliableHeaderBytes = 1;
        /// <summary>
        /// The header bit set on a piece of a split reliable packet that has another piece after it.
        /// </summary>
        internal const byte MorePiecesFlag = 1;
        /// <summary>
        /// The longest host name a DNS name can be, in characters.
        /// </summary>
        private const int MaximumHostNameLength = 253;

        /// <summary>
        /// Sends one payload on the unreliable pipeline as one packet.
        /// </summary>
        /// <param name="driver">The driver to send through, updated this frame.</param>
        /// <param name="pipeline">The pipeline to send on.</param>
        /// <param name="networkConnection">The connection to send to.</param>
        /// <param name="payload">The bytes to send, copied into the driver's buffer.</param>
        /// <param name="statusCode"><see cref="StatusCode.Success"/> when the driver took the payload; otherwise why it refused it.</param>
        /// <returns><see langword="true"/> when the driver took the payload.</returns>
        /// <remarks>A payload longer than the driver carries is refused by the end of the send, which aborts it.</remarks>
        internal static bool TrySendUnreliable(ref NetworkDriver driver, NetworkPipeline pipeline, NetworkConnection networkConnection, ArraySegment<byte> payload, out StatusCode statusCode)
        {
            int beginStatus = driver.BeginSend(pipeline, networkConnection, out DataStreamWriter writer, payload.Count);

            if (beginStatus != (int)StatusCode.Success)
            {
                statusCode = (StatusCode)beginStatus;

                return false;
            }

            writer.WriteBytes(new Span<byte>(payload.Array, payload.Offset, payload.Count));

            int endStatus = driver.EndSend(writer);
            statusCode = endStatus >= 0 ? StatusCode.Success : (StatusCode)endStatus;

            return endStatus >= 0;
        }

        /// <summary>
        /// Reads one reliable packet of the driver, joining it to the pieces of its split packet received before.
        /// </summary>
        /// <param name="reader">The reader of a data event on the reliable pipeline.</param>
        /// <param name="networkConnection">The connection the packet arrived on.</param>
        /// <param name="splitPackets">The socket's split packets, which a piece is added to.</param>
        /// <param name="maximumPacketBytes">The largest packet accepted, or <see cref="UnityTransportSockets.UnsetMaximumClientPacketBytes"/> for no limit.</param>
        /// <param name="payload">The packet's bytes, in an array rented from <see cref="TrackedArrayPool{T0}"/> which the packet it is handed to owns.</param>
        /// <param name="isOverLimit"><see langword="true"/> when the packet would pass <paramref name="maximumPacketBytes"/>; the pieces joined so far have then been released, and the sender should be dropped.</param>
        /// <returns><see langword="true"/> when the packet completed one.</returns>
        internal static bool TryReadReliablePacket(ref DataStreamReader reader, NetworkConnection networkConnection, Dictionary<NetworkConnection, ArraySegment<byte>> splitPackets, uint maximumPacketBytes, out ArraySegment<byte> payload, out bool isOverLimit)
        {
            payload = default;
            isOverLimit = false;

            // A peer running this transport always sends a header, so a shorter packet is not one.
            if (reader.Length < ReliableHeaderBytes)
                return false;

            byte header = reader.ReadByte();
            int pieceBytes = reader.Length - ReliableHeaderBytes;
            bool hasMorePieces = (header & MorePiecesFlag) != 0;
            ArraySegment<byte> splitPacket = default;
            bool isJoining = splitPackets.Count > 0 && splitPackets.TryGetValue(networkConnection, out splitPacket);

            if (!hasMorePieces && !isJoining)
            {
                if (maximumPacketBytes is not UnityTransportSockets.UnsetMaximumClientPacketBytes && (uint)pieceBytes > maximumPacketBytes)
                {
                    isOverLimit = true;

                    return false;
                }

                byte[] bytes = TrackedArrayPool<byte>.Rent(pieceBytes);
                reader.ReadBytes(new Span<byte>(bytes, 0, pieceBytes));
                payload = new(bytes, 0, pieceBytes);

                return true;
            }

            // Checked before anything is copied, so a packet past the limit never grows the buffer.
            if (maximumPacketBytes is not UnityTransportSockets.UnsetMaximumClientPacketBytes && (ulong)splitPacket.Count + (ulong)pieceBytes > maximumPacketBytes)
            {
                DiscardSplitPacket(splitPackets, networkConnection);
                isOverLimit = true;

                return false;
            }

            byte[] splitBytes = splitPacket.Array ?? TrackedArrayPool<byte>.Rent(pieceBytes * 2);
            int splitLength = splitPacket.Count;

            if (splitBytes.Length < splitLength + pieceBytes)
                TrackedArrayPool<byte>.ResizeWithoutClearing(ref splitBytes, Math.Max(splitBytes.Length * 2, splitLength + pieceBytes));

            reader.ReadBytes(new Span<byte>(splitBytes, splitLength, pieceBytes));
            splitLength += pieceBytes;

            if (hasMorePieces)
            {
                splitPackets[networkConnection] = new(splitBytes, 0, splitLength);

                return false;
            }

            splitPackets.Remove(networkConnection);
            payload = new(splitBytes, 0, splitLength);

            return true;
        }

        /// <summary>
        /// Returns the pieces received so far of a closed connection's split reliable packet, which will never be completed.
        /// </summary>
        /// <param name="splitPackets">The socket's split packets.</param>
        /// <param name="networkConnection">The closed connection.</param>
        internal static void DiscardSplitPacket(Dictionary<NetworkConnection, ArraySegment<byte>> splitPackets, NetworkConnection networkConnection)
        {
            if (splitPackets.Remove(networkConnection, out ArraySegment<byte> splitPacket))
                TrackedArrayPool<byte>.Return(splitPacket.Array, clearArray: false);
        }

        /// <summary>
        /// Returns the pieces of every split reliable packet.
        /// </summary>
        /// <param name="splitPackets">The socket's split packets, which are emptied.</param>
        internal static void DiscardSplitPackets(Dictionary<NetworkConnection, ArraySegment<byte>> splitPackets)
        {
            foreach (KeyValuePair<NetworkConnection, ArraySegment<byte>> splitPacket in splitPackets)
                TrackedArrayPool<byte>.Return(splitPacket.Value.Array, clearArray: false);

            splitPackets.Clear();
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
        /// Turns an address as Unity Transport prints it into the usual text of an IP address, so it parses with <see cref="System.Net.IPAddress.Parse(string)"/>.
        /// </summary>
        /// <param name="addressText">An address as <c>ToFixedStringNoPort</c> prints it, such as <c>203.0.113.7</c> or <c>[0000:0000:0000:0000:0000:0000:0000:0001]</c>.</param>
        /// <returns>The address without brackets or leading zeros, such as <c>::1</c>, or <paramref name="addressText"/> unchanged when it is not an IP address.</returns>
        internal static string GetBareAddress(string addressText)
        {
            if (addressText.Length > 1 && addressText[0] == '[' && addressText[^1] == ']')
                addressText = addressText.Substring(1, addressText.Length - 2);

            return System.Net.IPAddress.TryParse(addressText, out System.Net.IPAddress ipAddress) ? ipAddress.ToString() : addressText;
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
