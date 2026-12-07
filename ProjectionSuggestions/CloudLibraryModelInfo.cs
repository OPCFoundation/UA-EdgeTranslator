namespace Opc.Ua.Edge.Translator
{
    using System.Collections.Generic;

    /// <summary>What the UA Cloud Library says about a model it found for a keyword search.</summary>
    /// <param name="NamespaceUri">The namespace URI of the model.</param>
    /// <param name="Title">The model's title, e.g. "PackML - Packaging Control".</param>
    /// <param name="Description">The model's description.</param>
    /// <param name="Keywords">The keywords the model was published with.</param>
    /// <param name="MatchedTypeName">True when one of its type names matched a "type:" keyword.</param>
    public sealed record CloudLibraryModelInfo(
        string NamespaceUri,
        string Title,
        string Description,
        IReadOnlyList<string> Keywords,
        bool MatchedTypeName = false);
}
