#if NUCLEUS_UNITY_TRANSPORT
using System;
using System.Collections.Generic;
using CodeBoost.Logging;
using CodeBoost.Performance;
using Unity.Collections;
using Unity.Networking.Transport;
using Unity.Networking.Transport.Error;

namespace Nucleus.Integrations.UnityTransport
{
    /// <summary>
    /// One socket's outbound reliable packets: each is sent in pieces the driver's reliable pipeline carries, and what the pipeline has no room for waits here.
    /// </summary>
    /// <remarks>
    /// The reliable pipeline holds a fixed window of packets in flight and the driver a fixed queue of send buffers, and a refused reliable
    /// packet would leave the peers disagreeing. So a reliable packet is split into pieces, each marked by a header byte, and the pieces the
    /// driver refuses for lack of room are copied into pooled arrays and handed over by <see cref="TryDrain"/> as the window opens.
    /// Unreliable packets never pass through here.
    /// </remarks>
    internal sealed class UnityTransportSendQueue
    {
        /// <summary>
        /// The connections that have reliable bytes waiting, and no others.
        /// </summary>
        internal readonly List<NetworkConnection> PendingNetworkConnections = new();
        /// <summary>
        /// The reliable pieces one flush may queue in the driver, which is half of its send queue.
        /// </summary>
        /// <remarks>A reliable burst then never takes the buffers the frame's unreliable state needs. Set with <see cref="SetSendQueueCapacity"/>.</remarks>
        internal int ReliablePiecesPerFlush { get; private set; } = NetworkParameterConstants.SendQueueCapacity / 2;
        /// <summary>
        /// The reliable packets each connection has waiting, in order.
        /// </summary>
        /// <remarks>An entry lives from the first packet a connection queues until the connection is discarded.</remarks>
        private readonly Dictionary<NetworkConnection, PendingSends> _pendingSendsByNetworkConnection = new();
        /// <summary>
        /// The reliable pieces queued in the driver since the last flush.
        /// </summary>
        private int _reliablePiecesSinceFlush;

        /// <summary>
        /// Sends a reliable packet now as far as the driver has room, and queues the rest behind the connection's earlier packets.
        /// </summary>
        /// <param name="driver">The driver to send through, updated this frame.</param>
        /// <param name="pipeline">The reliable pipeline.</param>
        /// <param name="networkConnection">The connection to send to.</param>
        /// <param name="payload">The packet's bytes, which are copied when queued.</param>
        /// <param name="maximumQueuedBytes">The most bytes the connection may have waiting, past which the link is refused.</param>
        /// <param name="statusCode"><see cref="StatusCode.Success"/> when the packet was sent or queued; otherwise why it was refused, which is <see cref="StatusCode.NetworkSendQueueFull"/> when the queue is past its cap.</param>
        /// <returns><see langword="true"/> when the packet was sent or queued, and <see langword="false"/> when the driver refused it or the queue is past its cap, which the caller answers by closing the link.</returns>
        /// <remarks>A packet behind a non-empty queue goes straight to the back of it, so the order holds.</remarks>
        internal bool TrySendReliable(ref NetworkDriver driver, NetworkPipeline pipeline, NetworkConnection networkConnection, ArraySegment<byte> payload, int maximumQueuedBytes, out StatusCode statusCode)
        {
            statusCode = StatusCode.Success;

            _pendingSendsByNetworkConnection.TryGetValue(networkConnection, out PendingSends pendingSends);

            int sentBytes = 0;

            if (pendingSends is null || pendingSends.Packets.Count == 0)
            {
                StatusCode sendStatusCode = SendPieces(ref driver, pipeline, networkConnection, payload.Array, payload.Offset, payload.Count, ref sentBytes);

                if (sendStatusCode is StatusCode.Success)
                    return true;

                if (sendStatusCode is not StatusCode.NetworkSendQueueFull)
                {
                    Logger<UnityTransportSockets>.LogError($"Unity Transport refused a reliable packet of [{payload.Count}] bytes for [{driver.GetRemoteEndpoint(networkConnection)}]: [{sendStatusCode}], so the link was closed.");
                    statusCode = sendStatusCode;

                    return false;
                }
            }

            int remainingBytes = payload.Count - sentBytes;

            if (pendingSends is null)
            {
                pendingSends = new();
                _pendingSendsByNetworkConnection.Add(networkConnection, pendingSends);
            }

            if ((long)pendingSends.QueuedBytes + remainingBytes > maximumQueuedBytes)
            {
                Logger<UnityTransportSockets>.LogError($"[{(long)pendingSends.QueuedBytes + remainingBytes}] reliable bytes would wait for [{driver.GetRemoteEndpoint(networkConnection)}], past the cap of [{maximumQueuedBytes}], so the link was closed.");
                statusCode = StatusCode.NetworkSendQueueFull;

                return false;
            }

            byte[] bytes = TrackedArrayPool<byte>.Rent(remainingBytes);
            Buffer.BlockCopy(payload.Array, payload.Offset + sentBytes, bytes, 0, remainingBytes);

            if (pendingSends.Packets.Count == 0)
                PendingNetworkConnections.Add(networkConnection);

            pendingSends.Packets.Enqueue(new(bytes, remainingBytes));
            pendingSends.QueuedBytes += remainingBytes;

            return true;
        }

        /// <summary>
        /// Hands a connection's waiting reliable packets to the driver, oldest first, as far as it has room.
        /// </summary>
        /// <param name="driver">The driver to send through, updated this frame.</param>
        /// <param name="pipeline">The reliable pipeline.</param>
        /// <param name="networkConnection">The connection.</param>
        /// <param name="statusCode">Why the driver refused a piece, or <see cref="StatusCode.Success"/> when it did not.</param>
        /// <returns><see langword="false"/> when the driver refused a piece for a reason other than lack of room, which the caller answers by closing the link.</returns>
        internal bool TryDrain(ref NetworkDriver driver, NetworkPipeline pipeline, NetworkConnection networkConnection, out StatusCode statusCode)
        {
            statusCode = StatusCode.Success;

            if (!_pendingSendsByNetworkConnection.TryGetValue(networkConnection, out PendingSends pendingSends))
                return true;

            while (pendingSends.Packets.Count > 0)
            {
                QueuedPacket queuedPacket = pendingSends.Packets.Peek();
                int sentBytes = pendingSends.HeadSentBytes;
                StatusCode sendStatusCode = SendPieces(ref driver, pipeline, networkConnection, queuedPacket.Bytes, offset: 0, queuedPacket.Count, ref sentBytes);

                pendingSends.QueuedBytes -= sentBytes - pendingSends.HeadSentBytes;
                pendingSends.HeadSentBytes = sentBytes;

                if (sendStatusCode is StatusCode.NetworkSendQueueFull)
                    return true;

                if (sendStatusCode is not StatusCode.Success)
                {
                    Logger<UnityTransportSockets>.LogError($"Unity Transport refused a queued reliable packet of [{queuedPacket.Count}] bytes for [{driver.GetRemoteEndpoint(networkConnection)}]: [{sendStatusCode}], so the link was closed.");
                    statusCode = sendStatusCode;

                    return false;
                }

                pendingSends.Packets.Dequeue();
                TrackedArrayPool<byte>.Return(queuedPacket.Bytes, clearArray: false);
                pendingSends.HeadSentBytes = 0;
            }

            PendingNetworkConnections.Remove(networkConnection);

            return true;
        }

        /// <summary>
        /// Gets how many reliable bytes a connection has waiting for room in the driver.
        /// </summary>
        /// <param name="networkConnection">The connection.</param>
        /// <returns>The unsent bytes, or zero when nothing waits.</returns>
        internal uint GetQueuedBytes(NetworkConnection networkConnection) => _pendingSendsByNetworkConnection.TryGetValue(networkConnection, out PendingSends pendingSends) ? (uint)pendingSends.QueuedBytes : 0u;

        /// <summary>
        /// Sizes the share of the driver's send queue that one flush's reliable pieces may take.
        /// </summary>
        /// <param name="sendQueueCapacity">How many packets the driver's send queue holds.</param>
        internal void SetSendQueueCapacity(int sendQueueCapacity) => ReliablePiecesPerFlush = sendQueueCapacity / 2;

        /// <summary>
        /// Lets the next flush take a fresh share of the driver's send queue.
        /// </summary>
        internal void OnFlushed() => _reliablePiecesSinceFlush = 0;

        /// <summary>
        /// Returns the reliable packets a closed connection had waiting, which the driver will never take.
        /// </summary>
        /// <param name="networkConnection">The closed connection.</param>
        internal void Discard(NetworkConnection networkConnection)
        {
            if (!_pendingSendsByNetworkConnection.Remove(networkConnection, out PendingSends pendingSends))
                return;

            ReturnPackets(pendingSends);
            PendingNetworkConnections.Remove(networkConnection);
        }

        /// <summary>
        /// Returns every waiting packet without handing any to the driver.
        /// </summary>
        internal void Clear()
        {
            foreach (KeyValuePair<NetworkConnection, PendingSends> pendingSends in _pendingSendsByNetworkConnection)
                ReturnPackets(pendingSends.Value);

            _pendingSendsByNetworkConnection.Clear();
            PendingNetworkConnections.Clear();
            _reliablePiecesSinceFlush = 0;
        }

        /// <summary>
        /// Sends bytes as reliable pieces until all are sent or the driver has no room.
        /// </summary>
        /// <param name="driver">The driver to send through.</param>
        /// <param name="pipeline">The reliable pipeline.</param>
        /// <param name="networkConnection">The connection to send to.</param>
        /// <param name="bytes">The array holding the packet.</param>
        /// <param name="offset">Where the packet starts in <paramref name="bytes"/>.</param>
        /// <param name="count">The packet's length, in bytes.</param>
        /// <param name="sentBytes">The bytes of the packet already sent, which the pieces sent here are added to.</param>
        /// <returns><see cref="StatusCode.Success"/> when the whole packet is sent, <see cref="StatusCode.NetworkSendQueueFull"/> when the driver or this flush has no room for the next piece, otherwise why the driver refused.</returns>
        /// <remarks>The last piece is never empty, so an empty packet sends one piece holding only the header.</remarks>
        private StatusCode SendPieces(ref NetworkDriver driver, NetworkPipeline pipeline, NetworkConnection networkConnection, byte[] bytes, int offset, int count, ref int sentBytes)
        {
            int payloadBytes = driver.GetMaxSupportedPayloadSize(networkConnection, pipeline);

            if (payloadBytes <= UnityTransportDriverIO.ReliableHeaderBytes)
                return payloadBytes < 0 ? (StatusCode)payloadBytes : StatusCode.NetworkPacketOverflow;

            int pieceBytes = payloadBytes - UnityTransportDriverIO.ReliableHeaderBytes;

            do
            {
                if (_reliablePiecesSinceFlush >= ReliablePiecesPerFlush)
                    return StatusCode.NetworkSendQueueFull;

                int length = Math.Min(pieceBytes, count - sentBytes);
                bool hasMorePieces = sentBytes + length < count;
                int statusCode = driver.BeginSend(pipeline, networkConnection, out DataStreamWriter writer, length + UnityTransportDriverIO.ReliableHeaderBytes);

                if (statusCode != (int)StatusCode.Success)
                    return (StatusCode)statusCode;

                writer.WriteByte(hasMorePieces ? UnityTransportDriverIO.MorePiecesFlag : (byte)0);
                writer.WriteBytes(new Span<byte>(bytes, offset + sentBytes, length));
                statusCode = driver.EndSend(writer);

                if (statusCode < 0)
                    return (StatusCode)statusCode;

                _reliablePiecesSinceFlush++;
                sentBytes += length;
            }
            while (sentBytes < count);

            return StatusCode.Success;
        }

        /// <summary>
        /// Returns the arrays of a connection's waiting packets to the pool.
        /// </summary>
        /// <param name="pendingSends">The connection's waiting packets, which are emptied.</param>
        private static void ReturnPackets(PendingSends pendingSends)
        {
            while (pendingSends.Packets.TryDequeue(out QueuedPacket queuedPacket))
                TrackedArrayPool<byte>.Return(queuedPacket.Bytes, clearArray: false);
        }

        /// <summary>
        /// The reliable packets one connection has waiting.
        /// </summary>
        private sealed class PendingSends
        {
            /// <summary>
            /// The packets, oldest first.
            /// </summary>
            public readonly Queue<QueuedPacket> Packets = new();
            /// <summary>
            /// How many bytes of the oldest packet have been sent already.
            /// </summary>
            public int HeadSentBytes;
            /// <summary>
            /// How many bytes of the waiting packets are still unsent.
            /// </summary>
            public int QueuedBytes;
        }

        /// <summary>
        /// A reliable packet, or the unsent tail of one, waiting for room in the driver.
        /// </summary>
        private readonly struct QueuedPacket
        {
            /// <summary>
            /// The array holding the packet, rented from <see cref="TrackedArrayPool{T0}"/>.
            /// </summary>
            public readonly byte[] Bytes;
            /// <summary>
            /// The length of the packet, in bytes.
            /// </summary>
            public readonly int Count;

            /// <summary>
            /// Creates a new instance.
            /// </summary>
            /// <param name="bytes">The array holding the packet.</param>
            /// <param name="count">The length of the packet, in bytes.</param>
            public QueuedPacket(byte[] bytes, int count)
            {
                Bytes = bytes;
                Count = count;
            }
        }
    }
}
#endif
