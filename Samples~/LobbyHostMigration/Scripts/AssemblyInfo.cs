#if NUCLEUS_UNITY_TRANSPORT && NUCLEUS_SAMPLES_MULTIPLAYER_SERVICES
using Nucleus.Serializers;

// The sample declares its own message, so it takes a bundle id of its own from the transport's block.
[assembly: NetworkBundle((ushort)(NetworkTypeRegistry.FrameworkBundleId - 502))]
#endif
