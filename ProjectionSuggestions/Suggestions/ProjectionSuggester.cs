namespace Opc.Ua.Edge.Translator.Suggestions
{
    using Opc.Ua.Edge.Translator.Diagnostics;
    using Opc.Ua.Edge.Translator.Models;
    using Serilog;
    using System;
    using System.Collections.Generic;
    using System.Globalization;
    using System.Linq;
    using System.Threading;
    using System.Threading.Tasks;

    /// <summary>
    /// What a WoT document is about: the vocabulary of its header (title, name, description,
    /// semantic types, protocol) and of its properties, and the kind of asset it describes.
    /// </summary>
    public sealed class DocumentProfile
    {
        private DocumentProfile(HashSet<string> headerTokens, HashSet<string> propertyTokens, IReadOnlyList<string> keywords, AssetCategory category, string protocol)
        {
            HeaderTokens = headerTokens;
            PropertyTokens = propertyTokens;
            Keywords = keywords;
            Category = category;
            Protocol = protocol;
        }

        public IReadOnlySet<string> HeaderTokens { get; }

        public IReadOnlySet<string> PropertyTokens { get; }

        /// <summary>The most telling tokens, header first, then by frequency.</summary>
        public IReadOnlyList<string> Keywords { get; }

        /// <summary>The kind of asset, or null when its vocabulary does not tell.</summary>
        public AssetCategory Category { get; }

        /// <summary>The scheme of the Thing's base URI without its transport, e.g. "modbus".</summary>
        public string Protocol { get; }

        /// <summary>Every token that says what the asset is, for ranking types and models.</summary>
        public HashSet<string> AllTokens()
        {
            HashSet<string> tokens = new(HeaderTokens, StringComparer.Ordinal);
            tokens.UnionWith(PropertyTokens);
            if (Category != null)
            {
                tokens.UnionWith(Category.ModelHints);
            }

            return tokens;
        }

        public static DocumentProfile From(WotMappingDocument document)
        {
            ArgumentNullException.ThrowIfNull(document);

            string protocol = null;
            if (!string.IsNullOrEmpty(document.Base) && Uri.TryCreate(document.Base, UriKind.Absolute, out Uri baseUri))
            {
                protocol = baseUri.Scheme.Split('+')[0];
            }

            List<string> header = [];
            header.AddRange(ProjectionVocabulary.Tokenize(document.Title));
            header.AddRange(ProjectionVocabulary.Tokenize(document.Name));
            header.AddRange(ProjectionVocabulary.Tokenize(document.Description));
            foreach (string semanticType in document.SemanticTypes)
            {
                // "saref:Meter" -> "meter"
                header.AddRange(ProjectionVocabulary.Tokenize(semanticType.Contains(':', StringComparison.Ordinal) ? semanticType[(semanticType.IndexOf(':', StringComparison.Ordinal) + 1)..] : semanticType));
            }

            List<string> properties = [];
            foreach (WotMappingProperty property in document.Properties)
            {
                properties.AddRange(TokensOf(property));
            }

            Dictionary<string, int> weights = new(StringComparer.Ordinal);
            foreach (string token in header)
            {
                weights[token] = weights.GetValueOrDefault(token) + 3;
            }

            foreach (string token in properties.Where(t => !t.StartsWith("phase", StringComparison.Ordinal)))
            {
                weights[token] = weights.GetValueOrDefault(token) + 1;
            }

            AssetCategory category = null;
            int best = 1;
            foreach (AssetCategory candidate in ProjectionVocabulary.Categories)
            {
                int score = candidate.Triggers.Sum(t => weights.GetValueOrDefault(t));
                if (score > best)
                {
                    best = score;
                    category = candidate;
                }
            }

            List<string> keywords = weights
                .OrderByDescending(p => p.Value)
                .ThenBy(p => p.Key, StringComparer.Ordinal)
                .Select(p => p.Key)
                .Take(12)
                .ToList();

            return new DocumentProfile(
                new HashSet<string>(header, StringComparer.Ordinal),
                new HashSet<string>(properties, StringComparer.Ordinal),
                keywords,
                category,
                protocol);
        }

        /// <summary>A property's tokens: its name, title and description, and the quantity of its unit.</summary>
        public static List<string> TokensOf(WotMappingProperty property)
        {
            List<string> tokens = ProjectionVocabulary.Tokenize(property.Name);
            tokens.AddRange(ProjectionVocabulary.Tokenize(property.Title));
            string quantity = ProjectionVocabulary.UnitQuantity(property.Unit);
            if (quantity != null)
            {
                tokens.Add(quantity);
            }

            return tokens;
        }
    }

    /// <summary>
    /// Suggests OPC UA projections for the unmapped properties of a WoT document: classifies
    /// the asset, matches each property against the fields of the loaded companion-model types
    /// and, when they do not cover the document, previews the best-ranked companion models of
    /// the nodesets folder and the UA Cloud Library, loads the most useful ones and matches again.
    /// </summary>
    public sealed class ProjectionSuggester
    {
        /// <summary>The minimum confidence of a suggestion.</summary>
        public const double DefaultThreshold = 0.5;

        /// <summary>Companion models are looked for until this share of the properties is covered.</summary>
        internal const double SufficientCoverage = 0.6;

        internal const int MaxModelsToPreview = 5;

        internal const int MaxModelsToLoad = 2;

        // A model is only loaded when it improves the suggestions by at least this much.
        private const double MinimumGain = 0.25;

        private const double RelatedTokenWeight = 0.75;

        private const double WeakMatchFactor = 0.6;

        public const double MaxMetadataScore = 4.0;

        private readonly IProjectionEnvironment _environment;

        public ProjectionSuggester(IProjectionEnvironment environment)
        {
            _environment = environment ?? throw new ArgumentNullException(nameof(environment));
        }

        public async Task<ProjectionSuggestionResult> SuggestAsync(WotMappingDocument document, IProgress<string> progress = null, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(document);

            ProjectionSuggestionResult result = new();
            DocumentProfile profile = DocumentProfile.From(document);
            result.Classification = profile.Category?.Name;
            result.UnmappedCount = document.Properties.Count(p => !p.IsMapped);
            if (result.UnmappedCount == 0)
            {
                result.Notes.Add("Every property is already mapped.");
                return result;
            }

            progress?.Report("Matching the properties against the loaded OPC UA types\u2026");
            IReadOnlyList<MappableType> types = await _environment.GetLoadedTypesAsync(cancellationToken).ConfigureAwait(false);
            List<PropertySuggestion> suggestions = Propose(document, types);

            // The types of the models previewed so far, kept so a runner-up can still be loaded
            // next to the best model without downloading it again; empty for an unusable model.
            Dictionary<string, IReadOnlyList<MappableType>> previews = new(StringComparer.Ordinal);
            IReadOnlyDictionary<string, CloudLibraryModelInfo> found = null;
            while (result.LoadedModels.Count < MaxModelsToLoad && Coverage(suggestions, result.UnmappedCount) < SufficientCoverage)
            {
                found ??= await SearchModelsAsync(SearchKeywords(profile), progress, cancellationToken).ConfigureAwait(false);
                ModelCandidate best = await FindBestModelAsync(document, profile, types, suggestions, previews, found, progress, result, cancellationToken).ConfigureAwait(false);
                if (best is null)
                {
                    break;
                }

                progress?.Report($"Loading the companion model {best.NamespaceUri}\u2026");
                bool loaded;
                try
                {
                    loaded = await _environment.LoadModelAsync(best.NamespaceUri, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    Log.Logger.Warning(ex, "Loading the companion model {NamespaceUri} for a projection suggestion failed.", best.NamespaceUri);
                    loaded = false;
                }

                if (!loaded)
                {
                    previews[best.NamespaceUri] = [];
                    result.Notes.Add($"The companion model {best.NamespaceUri} could not be loaded.");
                    continue;
                }

                result.LoadedModels.Add(best.NamespaceUri);
                types = await _environment.GetLoadedTypesAsync(cancellationToken).ConfigureAwait(false);
                suggestions = Propose(document, types);
            }

            result.Suggestions.AddRange(suggestions);
            return result;
        }

        /// <summary>
        /// Matches every unmapped property against the fields of <paramref name="types"/> and
        /// returns the best projection of each that reaches <paramref name="threshold"/>, with
        /// properties sharing a structure or object grouped onto one target NodeId.
        /// </summary>
        public static List<PropertySuggestion> Propose(WotMappingDocument document, IReadOnlyList<MappableType> types, double threshold = DefaultThreshold)
        {
            ArgumentNullException.ThrowIfNull(document);

            DocumentProfile profile = DocumentProfile.From(document);
            HashSet<string> context = profile.AllTokens();

            List<TypeIndex> index = (types ?? [])
                .Where(t => t.Fields is { Count: > 0 } && !string.IsNullOrEmpty(t.TypeNodeId))
                .Select(t => new TypeIndex(t, TypeRelevance(t, context)))
                .ToList();

            List<(WotMappingProperty Property, List<Candidate> Candidates)> matches = [];
            foreach (WotMappingProperty property in document.Properties.Where(p => !p.IsMapped))
            {
                HashSet<string> tokens = new(DocumentProfile.TokensOf(property), StringComparer.Ordinal);
                string normalized = Normalize(property.Name);
                List<Candidate> candidates = [];

                foreach (TypeIndex type in index)
                {
                    for (int i = 0; i < type.Type.Fields.Count; i++)
                    {
                        MappingField field = type.Type.Fields[i];
                        double score = FieldScore(tokens, normalized, type.FieldTokens[i], Normalize(field.Name));
                        if (score <= 0)
                        {
                            continue;
                        }

                        score *= ProjectionVocabulary.TypeCompatibility(property.Type, field.DataType);
                        score += 0.1 * type.Relevance;
                        if (type.Type.IsAbstract)
                        {
                            score -= 0.05;
                        }

                        if (score >= threshold * 0.8)
                        {
                            candidates.Add(new Candidate(type.Type, field, Math.Min(score, 1.0)));
                        }
                    }
                }

                if (candidates.Count > 0)
                {
                    matches.Add((property, candidates));
                }
            }

            // Prefer types that serve several properties, so one asset maps onto one model.
            Dictionary<string, int> support = new(StringComparer.Ordinal);
            foreach ((_, List<Candidate> candidates) in matches)
            {
                foreach (string type in candidates.Where(c => c.Score >= threshold).Select(c => c.Type.TypeNodeId).Distinct(StringComparer.Ordinal))
                {
                    support[type] = support.GetValueOrDefault(type) + 1;
                }
            }

            List<PropertySuggestion> suggestions = [];
            foreach ((WotMappingProperty property, List<Candidate> candidates) in matches)
            {
                Candidate best = candidates
                    .OrderByDescending(c => c.Score + 0.03 * Math.Min(support.GetValueOrDefault(c.Type.TypeNodeId) - 1, 5))
                    .ThenBy(c => c.Type.DisplayName, StringComparer.Ordinal)
                    .ThenBy(c => c.Field.Name, StringComparer.Ordinal)
                    .First();

                if (best.Score < threshold)
                {
                    continue;
                }

                suggestions.Add(new PropertySuggestion(
                    property.Name,
                    best.Type.TypeNodeId,
                    best.Type.DisplayName,
                    best.Type.NamespaceUri,
                    best.Field.Path,
                    Math.Round(best.Score, 2),
                    $"'{property.Name}' matches the {(best.Type.IsObjectType ? "variable" : "field")} '{best.Field.Name}' of {best.Type.DisplayName}"));
            }

            return AssignTargetNodeIds(document, suggestions);
        }

        /// <summary>
        /// Gives the properties projected onto different fields of the same type, and named
        /// alike apart from those fields ("VoltageL1-N", "VoltageL2-N", "VoltageL3-N" onto
        /// A, B and C), one shared target NodeId ("s=VoltageL-N"), so they form one value.
        /// A property whose NodeId was edited keeps it.
        /// </summary>
        public static List<PropertySuggestion> AssignTargetNodeIds(WotMappingDocument document, IReadOnlyList<PropertySuggestion> suggestions)
        {
            ArgumentNullException.ThrowIfNull(document);

            Dictionary<string, WotMappingProperty> properties = document.Properties.ToDictionary(p => p.Name, StringComparer.Ordinal);
            HashSet<string> suggested = new(suggestions.Select(s => s.PropertyName), StringComparer.Ordinal);
            HashSet<string> used = new(
                document.Properties.Where(p => !suggested.Contains(p.Name)).Select(p => p.MapToNodeId).Where(n => !string.IsNullOrEmpty(n)),
                StringComparer.Ordinal);

            List<PropertySuggestion> result = [.. suggestions];
            List<List<int>> groups = [];
            Dictionary<string, List<List<int>>> byKey = new(StringComparer.Ordinal);

            for (int i = 0; i < result.Count; i++)
            {
                PropertySuggestion suggestion = result[i];
                if (string.IsNullOrEmpty(suggestion.FieldPath)
                    || !properties.TryGetValue(suggestion.PropertyName, out WotMappingProperty property)
                    || property.MapToNodeId != WotMappingProperty.DefaultNodeId(property.Name))
                {
                    continue;
                }

                HashSet<string> residual = new(DocumentProfile.TokensOf(property), StringComparer.Ordinal);
                residual.ExceptWith(ProjectionVocabulary.TokenizeField(suggestion.FieldPath));
                string key = suggestion.TypeNodeId + "|" + string.Join(' ', residual.Order(StringComparer.Ordinal));

                if (!byKey.TryGetValue(key, out List<List<int>> keyGroups))
                {
                    byKey[key] = keyGroups = [];
                }

                // Each instance holds every field once; a repeated field starts another instance.
                List<int> group = keyGroups.FirstOrDefault(g => g.All(j => !string.Equals(result[j].FieldPath, suggestion.FieldPath, StringComparison.Ordinal)));
                if (group is null)
                {
                    group = [];
                    keyGroups.Add(group);
                    groups.Add(group);
                }

                group.Add(i);
            }

            foreach (List<int> group in groups.Where(g => g.Count > 1))
            {
                string fallback = TypeBaseName(result[group[0]].TypeName);
                string name = SharedName(group.Select(i => result[i].PropertyName).ToList(), fallback);
                string nodeId = WotMappingProperty.DefaultNodeId(name);
                for (int n = 2; used.Contains(nodeId) || suggested.Any(s => WotMappingProperty.DefaultNodeId(s) == nodeId && !group.Any(i => result[i].PropertyName == s)); n++)
                {
                    nodeId = WotMappingProperty.DefaultNodeId(name + "_" + n.ToString(CultureInfo.InvariantCulture));
                }

                used.Add(nodeId);
                foreach (int i in group)
                {
                    result[i] = result[i] with { NodeId = nodeId };
                }
            }

            return result;
        }

        /// <summary>
        /// Applies the suggestions to the document the way mapping a type by hand does: sets
        /// uav:mapToType, uav:mapByFieldPath and the shared uav:mapToNodeId, and declares the
        /// companion model in the @context. Returns the number of properties mapped.
        /// </summary>
        public static int Apply(WotMappingDocument document, IEnumerable<PropertySuggestion> suggestions)
        {
            ArgumentNullException.ThrowIfNull(document);

            int applied = 0;
            foreach (PropertySuggestion suggestion in suggestions ?? [])
            {
                WotMappingProperty property = document.Properties.FirstOrDefault(p => string.Equals(p.Name, suggestion.PropertyName, StringComparison.Ordinal));
                if (property is null || string.IsNullOrEmpty(suggestion.TypeNodeId))
                {
                    continue;
                }

                property.ApplyMapping(suggestion.TypeNodeId, suggestion.FieldPath);
                if (!string.IsNullOrEmpty(suggestion.NodeId))
                {
                    property.SetNodeId(suggestion.NodeId);
                }

                document.DeclareNamespace(suggestion.NamespaceUri);
                applied++;
            }

            return applied;
        }

        /// <summary>
        /// Ranks companion models by how well they fit the document: the words of their namespace
        /// URI and, for the models the UA Cloud Library search found (<paramref name="found"/>), of
        /// their title, keywords and description. The document's header and the model hints of
        /// its asset kind count most, its property names less. Models scoring zero are left out.
        /// </summary>
        public static List<ModelCandidate> RankModels(
            DocumentProfile profile,
            IEnumerable<string> namespaceUris,
            IEnumerable<string> extraTokens = null,
            IReadOnlyDictionary<string, CloudLibraryModelInfo> found = null)
        {
            ArgumentNullException.ThrowIfNull(profile);

            HashSet<string> hints = new(profile.Category?.ModelHints ?? [], StringComparer.Ordinal);
            HashSet<string> extra = new(extraTokens ?? [], StringComparer.Ordinal);
            List<ModelCandidate> ranked = [];

            foreach (string uri in (namespaceUris ?? []).Where(u => !string.IsNullOrWhiteSpace(u)).Distinct(StringComparer.Ordinal))
            {
                if (string.Equals(uri, Namespaces.OpcUa, StringComparison.Ordinal))
                {
                    continue;
                }

                HashSet<string> tokens = ProjectionVocabulary.ModelTokens(uri);
                double score = 2.0 * tokens.Count(profile.HeaderTokens.Contains)
                    + 1.5 * tokens.Count(hints.Contains)
                    + 2.0 * tokens.Count(extra.Contains)
                    + Math.Min(0.5 * tokens.Count(profile.PropertyTokens.Contains), 2.0);

                if (found != null && found.TryGetValue(uri, out CloudLibraryModelInfo info))
                {
                    score += MetadataScore(info, tokens, profile, hints, extra);
                }

                if (score > 0)
                {
                    // Prefer the OPC Foundation's own companion specifications on a tie.
                    if (uri.Contains("opcfoundation.org", StringComparison.OrdinalIgnoreCase))
                    {
                        score += 0.1;
                    }

                    ranked.Add(new ModelCandidate(uri, Math.Round(score, 2)));
                }
            }

            return ranked.OrderByDescending(m => m.Score).ThenBy(m => m.NamespaceUri, StringComparer.Ordinal).ToList();
        }

        /// <summary>
        /// What a model's Cloud Library entry adds to its rank: being found at all, a matching type
        /// name, and the document's words in its title and keywords (fully) or only its description
        /// (half) that its namespace URI does not already show, at most <see cref="MaxMetadataScore"/>,
        /// so a fitting model with a terse URI makes the shortlist without outweighing a model
        /// whose URI names the asset.
        /// </summary>
        public static double MetadataScore(CloudLibraryModelInfo info, IReadOnlySet<string> uriTokens, DocumentProfile profile, IReadOnlySet<string> hints, IReadOnlySet<string> extra)
        {
            HashSet<string> named = ProjectionVocabulary.ModelTokens(info.Title);
            foreach (string keyword in info.Keywords ?? [])
            {
                named.UnionWith(ProjectionVocabulary.ModelTokens(keyword));
            }

            HashSet<string> described = new(ProjectionVocabulary.Tokenize(info.Description), StringComparer.Ordinal);

            double score = info.MatchedTypeName ? 1.5 : 0.5;
            foreach (string token in profile.HeaderTokens.Concat(hints).Concat(extra).Distinct(StringComparer.Ordinal).Where(t => !uriTokens.Contains(t)))
            {
                score += named.Contains(token) ? 1.0 : described.Contains(token) ? 0.5 : 0.0;
            }

            return Math.Min(score, MaxMetadataScore);
        }

        /// <summary>
        /// The words to search the UA Cloud Library for: the document's header words and the
        /// model hints of its asset kind, or its most frequent property words when it has no
        /// header. Weak, phase and very short words are left out, as they match most models.
        /// </summary>
        public static List<string> SearchKeywords(DocumentProfile profile)
        {
            ArgumentNullException.ThrowIfNull(profile);

            List<string> words = [.. profile.Keywords.Where(profile.HeaderTokens.Contains)];
            words.AddRange(profile.Category?.ModelHints ?? []);
            if (words.Count == 0)
            {
                words.AddRange(profile.Keywords.Take(4));
            }

            return words
                .Where(w => w.Length >= 3 && !ProjectionVocabulary.IsWeak(w) && !w.StartsWith("phase", StringComparison.Ordinal))
                .Distinct(StringComparer.Ordinal)
                .Take(CloudLibrarySearch.MaxSearchTerms)
                .ToList();
        }

        /// <summary>
        /// The models the UA Cloud Library search finds for <paramref name="keywords"/>, by
        /// namespace URI; empty when the search is not possible, so ranking falls back to the
        /// namespace URIs alone.
        /// </summary>
        private async Task<IReadOnlyDictionary<string, CloudLibraryModelInfo>> SearchModelsAsync(IReadOnlyCollection<string> keywords, IProgress<string> progress, CancellationToken cancellationToken)
        {
            if (keywords.Count == 0)
            {
                return new Dictionary<string, CloudLibraryModelInfo>(StringComparer.Ordinal);
            }

            progress?.Report($"Searching the UA Cloud Library for {string.Join(", ", keywords)}\u2026");
            try
            {
                IReadOnlyList<CloudLibraryModelInfo> models = await _environment.FindModelsAsync(keywords, cancellationToken).ConfigureAwait(false);
                return (models ?? []).GroupBy(m => m.NamespaceUri, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Log.Logger.Warning(ex, "Searching the UA Cloud Library for a projection suggestion failed.");
                return new Dictionary<string, CloudLibraryModelInfo>(StringComparer.Ordinal);
            }
        }

        /// <summary>The share of the unmapped properties the suggestions cover.</summary>
        internal static double Coverage(IReadOnlyCollection<PropertySuggestion> suggestions, int unmapped)
            => unmapped == 0 ? 1.0 : (double)suggestions.Count / unmapped;

        /// <summary>
        /// Previews the best-ranked companion models that are not loaded yet and returns the
        /// one that would improve the suggestions most, or null when none would.
        /// </summary>
        private async Task<ModelCandidate> FindBestModelAsync(
            WotMappingDocument document,
            DocumentProfile profile,
            IReadOnlyList<MappableType> loadedTypes,
            List<PropertySuggestion> current,
            Dictionary<string, IReadOnlyList<MappableType>> previews,
            IReadOnlyDictionary<string, CloudLibraryModelInfo> found,
            IProgress<string> progress,
            ProjectionSuggestionResult result,
            CancellationToken cancellationToken)
        {
            progress?.Report($"Looking for a suitable companion model in {_environment.ModelSources}\u2026");

            IReadOnlyList<string> available;
            try
            {
                available = await _environment.GetAvailableModelsAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Log.Logger.Warning(ex, "Listing the companion models for a projection suggestion failed.");
                result.Notes.Add("The available companion models could not be listed.");
                return null;
            }

            HashSet<string> loaded = new(_environment.GetLoadedNamespaces(), StringComparer.Ordinal);
            List<ModelCandidate> candidates = RankModels(profile, available.Where(u => !loaded.Contains(u) && !(previews.TryGetValue(u, out IReadOnlyList<MappableType> p) && p.Count == 0)), found: found)
                .Take(MaxModelsToPreview)
                .ToList();

            if (candidates.Count == 0)
            {
                if (previews.Count == 0)
                {
                    result.Notes.Add(available.Count == 0
                        ? $"No companion models are available: {_environment.NoModelsHint}."
                        : "None of the available companion models fits this asset.");
                }

                return null;
            }

            double currentScore = current.Sum(s => s.Score);
            ModelCandidate best = null;
            double bestGain = MinimumGain;

            foreach (ModelCandidate candidate in candidates)
            {
                if (!previews.TryGetValue(candidate.NamespaceUri, out IReadOnlyList<MappableType> previewTypes))
                {
                    progress?.Report($"Checking the types of {candidate.NamespaceUri}\u2026");

                    string nodeSet;
                    try
                    {
                        nodeSet = await _environment.GetModelNodeSetAsync(candidate.NamespaceUri, cancellationToken).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        Log.Logger.Warning(ex, "Downloading the companion model {NamespaceUri} for a projection suggestion failed.", candidate.NamespaceUri);
                        nodeSet = null;
                    }

                    previewTypes = NodeSetTypeReader.Read(nodeSet);
                    previews[candidate.NamespaceUri] = previewTypes;
                }

                if (previewTypes.Count == 0)
                {
                    continue;
                }

                List<PropertySuggestion> preview = Propose(document, [.. loadedTypes, .. previewTypes]);

                // A small bonus for the URI rank breaks ties between equally useful models.
                double gain = preview.Sum(s => s.Score) - currentScore + 0.01 * candidate.Score;
                if (gain > bestGain)
                {
                    bestGain = gain;
                    best = candidate;
                }
            }

            if (best is null && result.LoadedModels.Count == 0)
            {
                result.Notes.Add($"Checked {string.Join(", ", candidates.Select(c => c.NamespaceUri))}, but none of their types fits the properties.");
            }

            return best;
        }

        /// <summary>
        /// How well a field fits a property, between 0 and 1: 1 for the same name, otherwise
        /// the shared tokens weighed by both the overlap and how much of the field they explain.
        /// </summary>
        internal static double FieldScore(IReadOnlySet<string> propertyTokens, string propertyName, IReadOnlyCollection<string> fieldTokens, string fieldName)
        {
            if (!string.IsNullOrEmpty(fieldName) && string.Equals(propertyName, fieldName, StringComparison.Ordinal))
            {
                return 1.0;
            }

            if (fieldTokens.Count == 0 || propertyTokens.Count == 0)
            {
                return 0;
            }

            // A related token ("error" for "alarm") counts less than the same one.
            double shared = fieldTokens.Sum(f => propertyTokens.Contains(f) ? 1.0 : propertyTokens.Any(p => ProjectionVocabulary.AreRelated(p, f)) ? RelatedTokenWeight : 0.0);
            if (shared == 0)
            {
                return 0;
            }

            double dice = 2.0 * shared / (propertyTokens.Count + fieldTokens.Count);
            double explained = shared / fieldTokens.Count;
            double score = 0.5 * dice + 0.5 * explained;

            // Sharing only an identifier word ("Recipe_ID" and a counter's "ID") is a weak match.
            bool telling = fieldTokens.Any(f => propertyTokens.Contains(f) ? !ProjectionVocabulary.IsWeak(f) : propertyTokens.Any(p => ProjectionVocabulary.AreRelated(p, f)));
            return telling ? score : WeakMatchFactor * score;
        }

        /// <summary>How much a type's name and model speak to the document, between 0 and 1.</summary>
        internal static double TypeRelevance(MappableType type, IReadOnlySet<string> context)
        {
            HashSet<string> tokens = new(ProjectionVocabulary.Tokenize(type.DisplayName), StringComparer.Ordinal);
            if (tokens.Count == 0)
            {
                return 0;
            }

            double name = (double)tokens.Count(context.Contains) / tokens.Count;
            double model = ProjectionVocabulary.ModelTokens(type.NamespaceUri).Any(context.Contains) ? 1.0 : 0.0;
            return Math.Min(1.0, 0.6 * name + 0.4 * model);
        }

        /// <summary>A name made of the common start and end of <paramref name="names"/>, or <paramref name="fallback"/>.</summary>
        internal static string SharedName(IReadOnlyList<string> names, string fallback)
        {
            if (names.Count == 0)
            {
                return fallback;
            }

            string prefix = names.Aggregate((a, b) => a[..CommonPrefixLength(a, b)]);
            string suffix = names.Aggregate((a, b) => a[^CommonSuffixLength(a, b)..]);
            int shortest = names.Min(n => n.Length);
            if (prefix.Length + suffix.Length > shortest)
            {
                suffix = suffix[(prefix.Length + suffix.Length - shortest)..];
            }

            // "CurrentL1".."CurrentL3" share "Current", not "CurrentL"; "VoltageL1-N".. keep "VoltageL-N".
            if (suffix.Trim('-', '_', '.', ' ', ':').Length == 0)
            {
                foreach (string marker in new[] { "Phase", "phase", "Line", "line", "Ph", "ph", "L" })
                {
                    if (prefix.Length > marker.Length && prefix.EndsWith(marker, StringComparison.Ordinal))
                    {
                        prefix = prefix[..^marker.Length];
                        break;
                    }
                }
            }

            string name = (prefix + suffix).Trim('-', '_', '.', ' ', ':');
            return name.Count(char.IsLetterOrDigit) >= 3 ? name : fallback;
        }

        private static string TypeBaseName(string typeName)
        {
            string name = typeName ?? "Value";
            foreach (string suffix in new[] { "DataType", "Type" })
            {
                if (name.Length > suffix.Length && name.EndsWith(suffix, StringComparison.Ordinal))
                {
                    return name[..^suffix.Length];
                }
            }

            return name;
        }

        private static int CommonPrefixLength(string a, string b)
        {
            int length = 0;
            while (length < a.Length && length < b.Length && a[length] == b[length])
            {
                length++;
            }

            return length;
        }

        private static int CommonSuffixLength(string a, string b)
        {
            int length = 0;
            while (length < a.Length && length < b.Length && a[a.Length - 1 - length] == b[b.Length - 1 - length])
            {
                length++;
            }

            return length;
        }

        private static string Normalize(string name)
            => new((name ?? string.Empty).Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());

        private sealed record Candidate(MappableType Type, MappingField Field, double Score);

        private sealed class TypeIndex
        {
            public TypeIndex(MappableType type, double relevance)
            {
                Type = type;
                Relevance = relevance;
                FieldTokens = type.Fields.Select(f => (IReadOnlyCollection<string>)new HashSet<string>(ProjectionVocabulary.TokenizeField(f.Name), StringComparer.Ordinal)).ToList();
            }

            public MappableType Type { get; }

            public double Relevance { get; }

            public IReadOnlyList<IReadOnlyCollection<string>> FieldTokens { get; }
        }
    }
}
