namespace Opc.Ua.Edge.Translator.Suggestions
{
    using Opc.Ua.Edge.Translator.Diagnostics;
    using Opc.Ua.Edge.Translator.Models;
    using System;
    using System.Collections.Generic;
    using System.ComponentModel;
    using System.Globalization;
    using System.Linq;
    using System.Text;
    using System.Threading;
    using System.Threading.Tasks;

    /// <summary>
    /// The tools the GitHub Copilot agent suggests projections with: it inspects the Thing,
    /// searches the loaded types and the companion models, loads models and proposes
    /// mappings, which are validated here before they become suggestions. Independent of
    /// the Copilot SDK, so the tools can be tested on their own.
    /// </summary>
    public sealed class ProjectionAgentTools
    {
        /// <summary>The most companion models the agent may load in one run.</summary>
        public const int MaxModelLoads = 3;

        private const int MaxResults = 15;

        private readonly WotMappingDocument _document;
        private readonly IProjectionEnvironment _environment;
        private readonly IProgress<string> _progress;
        private readonly SemaphoreSlim _gate = new(1, 1);
        private readonly Dictionary<string, PropertySuggestion> _proposals = new(StringComparer.Ordinal);
        private readonly Dictionary<string, IReadOnlyList<MappableType>> _previews = new(StringComparer.Ordinal);
        private IReadOnlyList<MappableType> _types;

        public ProjectionAgentTools(WotMappingDocument document, IProjectionEnvironment environment, IProgress<string> progress = null)
        {
            _document = document ?? throw new ArgumentNullException(nameof(document));
            _environment = environment ?? throw new ArgumentNullException(nameof(environment));
            _progress = progress;
        }

        /// <summary>The companion models the agent loaded.</summary>
        public List<string> LoadedModels { get; } = [];

        /// <summary>The validated proposals, by property.</summary>
        public IReadOnlyCollection<PropertySuggestion> Proposals => _proposals.Values;

        [Description("Describes the Thing: its title, description, semantic types, protocol, the kind of asset it most likely is, and every property that has no OPC UA projection yet, with its data type, unit and title.")]
        public Task<string> DescribeThingAsync()
        {
            DocumentProfile profile = DocumentProfile.From(_document);
            StringBuilder text = new();
            text.AppendLine($"Title: {_document.Title}");
            Append(text, "Description", _document.Description);
            Append(text, "Semantic types", string.Join(", ", _document.SemanticTypes));
            Append(text, "Protocol", profile.Protocol);
            text.AppendLine($"Likely asset kind: {profile.Category?.Name ?? "unknown"}");
            text.AppendLine($"Keywords: {string.Join(", ", profile.Keywords)}");
            text.AppendLine("Unmapped properties (name | type | unit | title):");
            foreach (WotMappingProperty property in _document.Properties.Where(p => !p.IsMapped))
            {
                text.AppendLine($"- {property.Name} | {property.Type} | {property.Unit} | {property.Title}");
            }

            return Task.FromResult(text.ToString());
        }

        [Description("Searches the OPC UA ObjectTypes and structure DataTypes already loaded in the address space for the given keywords and lists the best matches with their node ids and their variables or fields (name:data type).")]
        public async Task<string> SearchLoadedTypesAsync(
            [Description("Keywords, e.g. 'energy voltage current phase'.")] string query,
            CancellationToken cancellationToken = default)
        {
            _progress?.Report($"Copilot is searching the loaded types for '{query}'\u2026");
            IReadOnlyList<MappableType> types = await GetTypesAsync(cancellationToken).ConfigureAwait(false);
            List<MappableType> matches = Rank(types, query);
            return matches.Count == 0
                ? "No loaded type matches. Search the companion models and load a suitable one."
                : Describe(matches);
        }

        [Description("Searches the companion models (OPC UA information models) that are available in the local nodesets folder and the UA Cloud Library but not loaded yet, by their namespace URI, title, description and keywords, and lists the best matches. Prefix a keyword with type: to find the models that define a type of that name, e.g. 'type:Pump'.")]
        public async Task<string> SearchCompanionModelsAsync(
            [Description("Keywords, e.g. 'energy meter', 'pump' or 'packaging type:PackMLCount'.")] string query,
            CancellationToken cancellationToken = default)
        {
            _progress?.Report($"Copilot is searching the companion models for '{query}'\u2026");
            IReadOnlyList<string> available = await _environment.GetAvailableModelsAsync(cancellationToken).ConfigureAwait(false);
            HashSet<string> loaded = new(_environment.GetLoadedNamespaces(), StringComparer.Ordinal);

            string[] terms = (query ?? string.Empty).Split([' ', ',', ';', '\t', '\n'], StringSplitOptions.RemoveEmptyEntries);
            List<string> keywords = terms.SelectMany(t => ProjectionVocabulary.Tokenize(t.StartsWith(CloudLibrarySearch.TypePrefix, StringComparison.OrdinalIgnoreCase) ? t[CloudLibrarySearch.TypePrefix.Length..] : t)).ToList();
            List<string> search = [.. terms.Where(t => t.StartsWith(CloudLibrarySearch.TypePrefix, StringComparison.OrdinalIgnoreCase)), .. keywords];

            Dictionary<string, CloudLibraryModelInfo> found = new(StringComparer.Ordinal);
            try
            {
                foreach (CloudLibraryModelInfo model in await _environment.FindModelsAsync(search, cancellationToken).ConfigureAwait(false) ?? [])
                {
                    found.TryAdd(model.NamespaceUri, model);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Serilog.Log.Logger.Warning(ex, "Copilot's UA Cloud Library search for {Query} failed.", query);
            }

            List<ModelCandidate> ranked = ProjectionSuggester.RankModels(DocumentProfile.From(_document), available.Where(u => !loaded.Contains(u)), keywords, found);
            if (ranked.Count == 0)
            {
                return available.Count == 0 ? "No companion models are available." : "No companion model matches; try other keywords.";
            }

            return string.Join('\n', ranked.Take(MaxResults).Select(m =>
                m.NamespaceUri
                + (found.TryGetValue(m.NamespaceUri, out CloudLibraryModelInfo info) && !string.IsNullOrWhiteSpace(info.Title) ? $" \"{info.Title}\"" : string.Empty)
                + $" (relevance {m.Score.ToString("0.##", CultureInfo.InvariantCulture)})"));
        }

        [Description("Lists the types of a companion model that is not loaded yet, filtered by keywords, with their variables or fields, so you can judge whether loading it helps.")]
        public async Task<string> PreviewCompanionModelAsync(
            [Description("The namespace URI of the companion model.")] string namespaceUri,
            [Description("Keywords to filter its types by; empty lists all.")] string query = null,
            CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(namespaceUri))
            {
                return "Name the namespace URI of a companion model.";
            }

            namespaceUri = namespaceUri.Trim();
            _progress?.Report($"Copilot is checking the types of {namespaceUri}\u2026");

            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (!_previews.TryGetValue(namespaceUri, out IReadOnlyList<MappableType> types))
                {
                    string nodeSet = await _environment.GetModelNodeSetAsync(namespaceUri, cancellationToken).ConfigureAwait(false);
                    _previews[namespaceUri] = types = NodeSetTypeReader.Read(nodeSet);
                }

                if (types.Count == 0)
                {
                    return $"The companion model {namespaceUri} is not available or defines no mappable types.";
                }

                List<MappableType> matches = string.IsNullOrWhiteSpace(query) ? types.Take(MaxResults).ToList() : Rank(types, query);
                return matches.Count == 0 ? $"None of the {types.Count} types of {namespaceUri} matches '{query}'." : Describe(matches);
            }
            finally
            {
                _gate.Release();
            }
        }

        [Description("Loads a companion model, with the models it requires, into the address space so its types can be mapped onto. Load only models whose types fit the Thing.")]
        public async Task<string> LoadCompanionModelAsync(
            [Description("The namespace URI of the companion model.")] string namespaceUri,
            CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(namespaceUri))
            {
                return "Name the namespace URI of a companion model.";
            }

            namespaceUri = namespaceUri.Trim();
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (_environment.GetLoadedNamespaces().Contains(namespaceUri))
                {
                    return $"{namespaceUri} is already loaded.";
                }

                if (LoadedModels.Count >= MaxModelLoads)
                {
                    return $"No more companion models can be loaded in this run (the limit is {MaxModelLoads}).";
                }

                _progress?.Report($"Copilot is loading the companion model {namespaceUri}\u2026");
                bool loaded = await _environment.LoadModelAsync(namespaceUri, cancellationToken).ConfigureAwait(false);
                if (!loaded)
                {
                    return $"The companion model {namespaceUri} could not be loaded.";
                }

                LoadedModels.Add(namespaceUri);
                _types = null;
                return $"Loaded {namespaceUri}. Search the loaded types again to see its types.";
            }
            finally
            {
                _gate.Release();
            }
        }

        [Description("Proposes projecting a WoT property onto a variable of a loaded ObjectType or a field of a loaded structure DataType. Properties that describe one quantity in several phases or axes (e.g. L1, L2, L3) should map onto the fields of the same structure. Returns whether the proposal was accepted.")]
        public async Task<string> ProposeMappingAsync(
            [Description("The name of the WoT property.")] string propertyName,
            [Description("The node id of the loaded type, exactly as listed by search_loaded_types.")] string typeNodeId,
            [Description("The name of the type's variable or field.")] string fieldPath,
            CancellationToken cancellationToken = default)
        {
            WotMappingProperty property = _document.Properties.FirstOrDefault(p => string.Equals(p.Name, propertyName?.Trim(), StringComparison.Ordinal));
            if (property is null)
            {
                return $"Rejected: the Thing has no property '{propertyName}'.";
            }

            if (property.IsMapped)
            {
                return $"Rejected: '{property.Name}' is already mapped.";
            }

            IReadOnlyList<MappableType> types = await GetTypesAsync(cancellationToken).ConfigureAwait(false);
            MappableType type = types.FirstOrDefault(t => string.Equals(t.TypeNodeId, typeNodeId?.Trim(), StringComparison.Ordinal));
            if (type is null)
            {
                return $"Rejected: '{typeNodeId}' is not a loaded type; use a node id listed by search_loaded_types, loading its companion model first if needed.";
            }

            MappingField field = type.Fields.FirstOrDefault(f => string.Equals(f.Path, fieldPath?.Trim(), StringComparison.OrdinalIgnoreCase))
                ?? type.Fields.FirstOrDefault(f => string.Equals(f.Name, fieldPath?.Trim(), StringComparison.OrdinalIgnoreCase));
            if (field is null)
            {
                return $"Rejected: {type.DisplayName} has no variable or field '{fieldPath}'; it has {string.Join(", ", type.Fields.Select(f => f.Name))}.";
            }

            // 0.3 is what TypeCompatibility gives clearly incompatible types, e.g. a number onto a Boolean.
            double compatibility = ProjectionVocabulary.TypeCompatibility(property.Type, field.DataType);
            if (compatibility < 0.35)
            {
                return $"Rejected: the {property.Type} property '{property.Name}' cannot hold the {field.DataType} value of '{field.Name}'.";
            }

            lock (_proposals)
            {
                _proposals[property.Name] = new PropertySuggestion(
                    property.Name,
                    type.TypeNodeId,
                    type.DisplayName,
                    type.NamespaceUri,
                    field.Path,
                    Math.Round(compatibility, 2),
                    $"GitHub Copilot projected '{property.Name}' onto '{field.Name}' of {type.DisplayName}");
            }

            return $"Accepted: '{property.Name}' -> {type.DisplayName}.{field.Path}.";
        }

        [Description("Returns the projections the built-in heuristic suggests from the loaded types, as a starting point to review.")]
        public async Task<string> HeuristicSuggestionsAsync(CancellationToken cancellationToken = default)
        {
            IReadOnlyList<MappableType> types = await GetTypesAsync(cancellationToken).ConfigureAwait(false);
            List<PropertySuggestion> suggestions = ProjectionSuggester.Propose(_document, types);
            if (suggestions.Count == 0)
            {
                return "The heuristic has no suggestion from the loaded types.";
            }

            return string.Join('\n', suggestions.Select(s => $"{s.PropertyName} -> {s.TypeNodeId} ({s.TypeName}) field {s.FieldPath}, confidence {s.Score.ToString("0.##", CultureInfo.InvariantCulture)}"));
        }

        /// <summary>The accepted proposals as suggestions, grouped onto shared target NodeIds.</summary>
        public List<PropertySuggestion> BuildSuggestions()
        {
            List<PropertySuggestion> proposals;
            lock (_proposals)
            {
                proposals = [.. _proposals.Values.OrderBy(p => p.PropertyName, StringComparer.Ordinal)];
            }

            return ProjectionSuggester.AssignTargetNodeIds(_document, proposals);
        }

        private async Task<IReadOnlyList<MappableType>> GetTypesAsync(CancellationToken cancellationToken)
        {
            IReadOnlyList<MappableType> types = _types;
            if (types is null)
            {
                types = await _environment.GetLoadedTypesAsync(cancellationToken).ConfigureAwait(false);
                _types = types;
            }

            return types;
        }

        private static List<MappableType> Rank(IReadOnlyList<MappableType> types, string query)
        {
            HashSet<string> keywords = new(ProjectionVocabulary.Tokenize(query), StringComparer.Ordinal);
            if (keywords.Count == 0)
            {
                return [];
            }

            return types
                .Select(t => (Type: t, Score: 2 * ProjectionVocabulary.Tokenize(t.DisplayName).Count(keywords.Contains)
                    + t.Fields.Sum(f => ProjectionVocabulary.TokenizeField(f.Name).Count(keywords.Contains))
                    + ProjectionVocabulary.ModelTokens(t.NamespaceUri).Count(keywords.Contains)))
                .Where(m => m.Score > 0)
                .OrderByDescending(m => m.Score)
                .ThenBy(m => m.Type.DisplayName, StringComparer.Ordinal)
                .Take(MaxResults)
                .Select(m => m.Type)
                .ToList();
        }

        private static string Describe(IEnumerable<MappableType> types)
        {
            StringBuilder text = new();
            foreach (MappableType type in types)
            {
                text.Append(type.TypeNodeId).Append(" | ").Append(type.DisplayName)
                    .Append(type.IsObjectType ? " (ObjectType" : " (structure DataType")
                    .Append(type.IsAbstract ? ", abstract)" : ")")
                    .Append(": ")
                    .AppendLine(string.Join(", ", type.Fields.Take(40).Select(f => string.IsNullOrEmpty(f.DataType) ? f.Name : f.Name + ":" + f.DataType)));
            }

            return text.ToString();
        }

        private static void Append(StringBuilder text, string label, string value)
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                text.AppendLine($"{label}: {value}");
            }
        }
    }
}
