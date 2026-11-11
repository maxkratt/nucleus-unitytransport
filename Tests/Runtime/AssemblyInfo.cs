using Nucleus.Serializers;

// The test assembly declares its own network types, so it takes a bundle id of its own from the transport's block.
[assembly: NetworkBundle((ushort)(NetworkTypeRegistry.FrameworkBundleId - 501))]
