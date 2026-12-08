namespace Opc.Ua.Edge.Translator
{
    using Opc.Ua.Server;
    using System.Threading;
    using System.Threading.Tasks;

    /// <summary>
    /// Creates the UA Edge Translator node manager for the hosted OPC UA server.
    /// Registered with <c>IOpcUaServerBuilder.AddNodeManager</c> so the SDK's hosted
    /// service adds it to the server instead of a hand-written
    /// <c>CreateMasterNodeManager</c> override.
    /// </summary>
    public sealed class UANodeManagerFactory : IAsyncNodeManagerFactory
    {
        public ArrayOf<string> NamespacesUris => new[] { "http://opcfoundation.org/UA/EdgeTranslator/" };

        public ValueTask<IAsyncNodeManager> CreateAsync(IServerInternal server, ApplicationConfiguration configuration, CancellationToken cancellationToken = default)
        {
            return new ValueTask<IAsyncNodeManager>(new UANodeManager(server, configuration));
        }
    }
}
