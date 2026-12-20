#if NUCLEUS_UNITY_TRANSPORT
using Unity.Networking.Transport.Analytics;

namespace Nucleus.Integrations.UnityTransport
{
    /// <summary>
    /// Unity Transport's live view of one link: its round trip time and its reliable pipeline's counters, and what this transport still has queued on it.
    /// </summary>
    /// <remarks>
    /// Read through <see cref="UnityTransportSockets.TryGetConnectionStatus"/>. Unity Transport measures all of it on the reliable pipeline, so
    /// the latency figures stay at zero until the link has sent reliable packets and heard them acknowledged, and they follow the reliable
    /// traffic only. There is no packet loss figure: the unreliable channel rides a pipeline that numbers nothing, so Unity Transport
    /// cannot count its losses. The reliable counters count from the start of the link, and a resend or a drop there is the closest
    /// sign of loss. Reading the status allocates nothing.
    /// </remarks>
    public readonly struct UnityTransportConnectionStatus
    {
        /// <summary>
        /// The latest round trip time measured on the link, in milliseconds.
        /// </summary>
        public uint LatencyMilliseconds { get; }
        /// <summary>
        /// A weighted average of the last few round trip times, in milliseconds.
        /// </summary>
        public float SmoothedLatencyMilliseconds { get; }
        /// <summary>
        /// The shortest round trip time seen on the link, in milliseconds.
        /// </summary>
        public uint MinimumLatencyMilliseconds { get; }
        /// <summary>
        /// The longest round trip time seen on the link, in milliseconds.
        /// </summary>
        public uint MaximumLatencyMilliseconds { get; }
        /// <summary>
        /// The standard deviation of the round trip times seen on the link, in milliseconds, which is its jitter.
        /// </summary>
        public float LatencyDeviationMilliseconds { get; }
        /// <summary>
        /// The reliable packets the link has sent, each piece of a split packet counted as one.
        /// </summary>
        public uint ReliablePacketsSent { get; }
        /// <summary>
        /// The reliable packets the link has received.
        /// </summary>
        public uint ReliablePacketsReceived { get; }
        /// <summary>
        /// The reliable packets the link has sent again for lack of an acknowledgement in time.
        /// </summary>
        /// <remarks>A figure that climbs with the sent count means the link is losing packets or its round trip is long.</remarks>
        public uint ReliablePacketsResent { get; }
        /// <summary>
        /// The reliable packets Unity Transport counted as dropped in transit.
        /// </summary>
        public uint ReliablePacketsDropped { get; }
        /// <summary>
        /// The reliable packets received more than once, which a resend that crossed its acknowledgement causes as much as the network does.
        /// </summary>
        public uint ReliablePacketsDuplicated { get; }
        /// <summary>
        /// The reliable bytes this transport holds back for the link because its driver had no room, not yet handed to Unity Transport.
        /// </summary>
        /// <remarks>A figure that keeps growing means the link cannot keep up with what the game sends; past its cap the link is closed.</remarks>
        public uint QueuedReliableBytes { get; }

        /// <summary>
        /// Creates a new instance from Unity Transport's own statistics.
        /// </summary>
        /// <param name="connectionStatistics">The statistics the driver reported for the link.</param>
        /// <param name="queuedReliableBytes">The reliable bytes this transport holds back for the link.</param>
        internal UnityTransportConnectionStatus(in ConnectionStatistics connectionStatistics, uint queuedReliableBytes)
        {
            LatencyMilliseconds = connectionStatistics.Latency.Current;
            SmoothedLatencyMilliseconds = connectionStatistics.Latency.SmoothedCurrent;
            MinimumLatencyMilliseconds = connectionStatistics.Latency.Minimum;
            MaximumLatencyMilliseconds = connectionStatistics.Latency.Maximum;
            LatencyDeviationMilliseconds = connectionStatistics.Latency.StandardDeviation;
            ReliablePacketsSent = (uint)connectionStatistics.Reliable.PacketsSent;
            ReliablePacketsReceived = (uint)connectionStatistics.Reliable.PacketsReceived;
            ReliablePacketsResent = (uint)connectionStatistics.Reliable.PacketsResent;
            ReliablePacketsDropped = (uint)connectionStatistics.Reliable.PacketsDropped;
            ReliablePacketsDuplicated = (uint)connectionStatistics.Reliable.PacketsDuplicated;
            QueuedReliableBytes = queuedReliableBytes;
        }
    }
}
#endif
