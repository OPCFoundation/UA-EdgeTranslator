namespace Opc.Ua.Edge.Translator.Suggestions
{
    using Opc.Ua.Edge.Translator.Diagnostics;
    using System.Collections.Generic;
    using System.Threading;
    using System.Threading.Tasks;

    /// <summary>
    /// An OPC UA type a WoT property can be projected onto: a structure DataType (mapped
    /// through one of its fields) or an ObjectType (mapped through one of its variables).
    /// </summary>
    /// <param name="TypeNodeId">The type as an expanded node id, e.g. <c>nsu=http://opcfoundation.org/UA/PNEM/;i=3005</c>.</param>
    /// <param name="DisplayName">The type's display name.</param>
    /// <param name="NamespaceUri">The companion model the type belongs to.</param>
    /// <param name="IsObjectType">True for an ObjectType, false for a structure DataType.</param>
    /// <param name="IsAbstract">True when the type is abstract.</param>
    /// <param name="Fields">The structure fields or ObjectType variables a property maps onto.</param>
    public sealed record MappableType(
        string TypeNodeId,
        string DisplayName,
        string NamespaceUri,
        bool IsObjectType,
        bool IsAbstract,
        IReadOnlyList<MappingField> Fields);

    /// <summary>A suggested projection of one WoT property.</summary>
    /// <param name="PropertyName">The WoT property.</param>
    /// <param name="TypeNodeId">The OPC UA type, for uav:mapToType.</param>
    /// <param name="TypeName">The display name of the type.</param>
    /// <param name="NamespaceUri">The companion model of the type, declared in the document's @context.</param>
    /// <param name="FieldPath">The field or variable, for uav:mapByFieldPath.</param>
    /// <param name="Score">Confidence between 0 and 1.</param>
    /// <param name="Reason">Why the projection was suggested.</param>
    public sealed record PropertySuggestion(
        string PropertyName,
        string TypeNodeId,
        string TypeName,
        string NamespaceUri,
        string FieldPath,
        double Score,
        string Reason)
    {
        /// <summary>
        /// The uav:mapToNodeId shared by every property projected onto the same structure or
        /// object, so their fields are combined into one value; null keeps the property's own.
        /// </summary>
        public string NodeId { get; init; }
    }

    /// <summary>A companion model ranked by how well it suits a WoT document.</summary>
    public sealed record ModelCandidate(string NamespaceUri, double Score);

    /// <summary>The outcome of suggesting projections for a WoT document.</summary>
    public sealed class ProjectionSuggestionResult
    {
        /// <summary>What the asset was classified as, e.g. "energy meter"; null when unclear.</summary>
        public string Classification { get; set; }

        /// <summary>The properties that had no projection when the suggestion started.</summary>
        public int UnmappedCount { get; set; }

        public List<PropertySuggestion> Suggestions { get; } = [];

        /// <summary>The companion models loaded to find suitable types.</summary>
        public List<string> LoadedModels { get; } = [];

        /// <summary>Remarks worth showing, e.g. why the Copilot agent was not used.</summary>
        public List<string> Notes { get; } = [];

        /// <summary>True when the GitHub Copilot agent produced the suggestions.</summary>
        public bool UsedCopilot { get; set; }

        /// <summary>The model(s) the GitHub Copilot agent ran on, as reported by the Copilot runtime; null when it did not run.</summary>
        public string CopilotModel { get; set; }
    }

    /// <summary>
    /// The address space and companion models a projection suggestion works against, so
    /// the suggestion logic can be tested without a running server.
    /// </summary>
    public interface IProjectionEnvironment
    {
        /// <summary>The types of the companion models loaded in the address space.</summary>
        Task<IReadOnlyList<MappableType>> GetLoadedTypesAsync(CancellationToken cancellationToken);

        /// <summary>The namespace URIs in the address space.</summary>
        IReadOnlyCollection<string> GetLoadedNamespaces();

        /// <summary>The companion models that can be loaded (local nodesets folder and UA Cloud Library).</summary>
        Task<IReadOnlyList<string>> GetAvailableModelsAsync(CancellationToken cancellationToken);

        /// <summary>Where the companion models come from, as shown to the user.</summary>
        string ModelSources => "the nodesets folder and the UA Cloud Library";

        /// <summary>What the user can do when no companion models are available.</summary>
        string NoModelsHint => "add NodeSets to the nodesets folder or configure the UA Cloud Library";

        /// <summary>
        /// Searches the UA Cloud Library for models whose title, description, namespace URI or
        /// keywords contain any of <paramref name="keywords"/> ("type:" keywords match type names);
        /// empty when it is not configured or cannot be reached.
        /// </summary>
        Task<IReadOnlyList<CloudLibraryModelInfo>> FindModelsAsync(IReadOnlyCollection<string> keywords, CancellationToken cancellationToken);

        /// <summary>The NodeSet2 XML of a companion model, without loading it; null when unavailable.</summary>
        Task<string> GetModelNodeSetAsync(string namespaceUri, CancellationToken cancellationToken);

        /// <summary>Loads a companion model, with its required models; true when it is loaded afterwards.</summary>
        Task<bool> LoadModelAsync(string namespaceUri, CancellationToken cancellationToken);
    }
}
