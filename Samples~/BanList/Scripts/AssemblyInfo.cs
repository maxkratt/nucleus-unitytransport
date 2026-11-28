#if NUCLEUS_UNITY_TRANSPORT
using Nucleus.Serializers;

// The sample declares its ban notice, so it takes a bundle id of its own from the transport's block.
[assembly: NetworkBundle((ushort)(NetworkTypeRegistry.FrameworkBundleId - 503))]
#endif
