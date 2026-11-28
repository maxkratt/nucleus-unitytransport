#if NUCLEUS_UNITY_TRANSPORT && NUCLEUS_SAMPLES_MULTIPLAYER_SERVICES
using Nucleus.Managers.Messages;
using Nucleus.Serializers;
using Nucleus.Systems;

namespace Nucleus.Integrations.UnityTransport.Samples.LobbyHostMigration
{
    /// <summary>
    /// Sent by every client to whoever hosts as soon as it is authenticated: the retention token of the capsule it controlled under
    /// the previous host, or an unset token when it had none.
    /// </summary>
    /// <remarks>
    /// The host hands the capsule that token retains back to the sender, or spawns a new one. A real game would check the claim
    /// against its own authentication first; here every player is trusted, so the token alone is the credential.
    /// </remarks>
    [NetworkType]
    public struct LobbyPlayerReturn : IMessage
    {
        /// <inheritdoc/>
        public bool IsAuthenticationRequired => true;

        /// <summary>
        /// The identifier half of the token, which is that of an unset token when the sender holds none.
        /// </summary>
        public uint RetentionTokenId;
        /// <summary>
        /// The generation half of the token.
        /// </summary>
        public uint RetentionTokenGeneration;

        /// <summary>
        /// Initializes the message from the token the sender holds.
        /// </summary>
        /// <param name="controllerRetentionToken">The token to present, which may be unset.</param>
        public LobbyPlayerReturn(ControllerRetentionToken controllerRetentionToken)
        {
            RetentionTokenId = controllerRetentionToken.Id;
            RetentionTokenGeneration = controllerRetentionToken.Generation;
        }
    }
}
#endif
