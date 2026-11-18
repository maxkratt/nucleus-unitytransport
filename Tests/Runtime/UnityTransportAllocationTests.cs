#if NUCLEUS_UNITY_TRANSPORT
using System;
using System.Collections.Generic;
using CodeBoost.Performance;
using NUnit.Framework;
using Unity.Collections;
using Unity.Networking.Transport;
using UnityEngine.TestTools.Constraints;
using Is = NUnit.Framework.Is;

namespace Nucleus.Integrations.UnityTransport.Tests
{
    /// <summary>
    /// Checks that the transport's reliable paths allocate no managed memory once their pools are warm.
    /// </summary>
    public class UnityTransportAllocationTests
    {
        /// <summary>
        /// The size of the split packet the case joins, in bytes.
        /// </summary>
        private const int SplitPacketBytes = 256 * 1024;
        /// <summary>
        /// The bytes each piece of the split packet carries after its header.
        /// </summary>
        private const int PieceBytes = 1200;
        /// <summary>
        /// The size of the packet that arrives in one piece, in bytes.
        /// </summary>
        private const int SinglePacketBytes = 400;

        /// <summary>
        /// Every piece of the split packet, then the one piece of the single packet.
        /// </summary>
        private readonly List<NativeArray<byte>> _pieces = new();
        /// <summary>
        /// The split packets the reads join, which the case keeps across reads as the sockets do.
        /// </summary>
        private readonly Dictionary<NetworkConnection, ArraySegment<byte>> _splitPackets = new();

        /// <summary>
        /// Releases the native arrays the case allocated.
        /// </summary>
        [TearDown]
        public void TearDown()
        {
            foreach (NativeArray<byte> piece in _pieces)
                piece.Dispose();

            _pieces.Clear();
            UnityTransportDriverIO.DiscardSplitPackets(_splitPackets);
        }

        /// <summary>
        /// The pieces of a 256 KiB packet and a packet of one piece are read and joined without allocating, once the pool holds arrays of their sizes.
        /// </summary>
        [Test]
        public void ReliablePieces_JoinedOnceWarm_AllocateNothing()
        {
            int pieceCount = (SplitPacketBytes + PieceBytes - 1) / PieceBytes;

            for (int i = 0; i < pieceCount; i++)
            {
                int bytesAfterHeader = Math.Min(PieceBytes, SplitPacketBytes - i * PieceBytes);
                _pieces.Add(NewPiece(bytesAfterHeader, hasMorePieces: i < pieceCount - 1));
            }

            _pieces.Add(NewPiece(SinglePacketBytes, hasMorePieces: false));

            // The first run fills the pool with the arrays the second run rents.
            ReadAndReturnPackets();

            Assert.That(ReadAndReturnPackets, Is.Not.AllocatingGCMemory());
            Assert.AreEqual(0, _splitPackets.Count, "A packet was left half joined.");
        }

        /// <summary>
        /// Builds one reliable piece as the driver would hand it over, header first.
        /// </summary>
        /// <param name="bytesAfterHeader">How many payload bytes the piece carries.</param>
        /// <param name="hasMorePieces">True to mark that another piece follows.</param>
        /// <returns>The piece, which the case disposes.</returns>
        private static NativeArray<byte> NewPiece(int bytesAfterHeader, bool hasMorePieces)
        {
            NativeArray<byte> piece = new(UnityTransportDriverIO.ReliableHeaderBytes + bytesAfterHeader, Allocator.Persistent);
            piece[0] = hasMorePieces ? UnityTransportDriverIO.MorePiecesFlag : (byte)0;

            return piece;
        }

        /// <summary>
        /// Reads every piece in order and returns each completed packet's array to the pool.
        /// </summary>
        private void ReadAndReturnPackets()
        {
            for (int i = 0; i < _pieces.Count; i++)
            {
                DataStreamReader reader = new(_pieces[i]);

                if (UnityTransportDriverIO.TryReadReliablePacket(ref reader, default, _splitPackets, UnityTransportSockets.UnsetMaximumClientPacketBytes, out ArraySegment<byte> payload, out bool _))
                    TrackedArrayPool<byte>.Return(payload.Array, clearArray: false);
            }
        }
    }
}
#endif
