namespace Opc.Ua.Edge.Translator
{
    using Newtonsoft.Json;
    using Newtonsoft.Json.Linq;
    using Serilog;
    using System;
    using System.Collections.Generic;
    using System.Linq;
    using System.Net.Http;
    using System.Net.Http.Headers;
    using System.Threading;
    using System.Threading.Tasks;

    /// <summary>
    /// The UA Cloud Library keyword search (infomodel/find), shared by UA Edge Translator and
    /// UA WoT Mapper.
    /// </summary>
    public static class CloudLibrarySearch
    {
        // The Cloud Library sorts its matches by namespace URI before applying the limit, so a
        // low limit would silently drop the models late in the alphabet.
        public const int MaxSearchResults = 500;

        public const int MaxSearchTerms = 20;

        public const string TypePrefix = "type:";

        /// <summary>
        /// Searches the UA Cloud Library at <paramref name="baseUrl"/> for the models whose title,
        /// description, namespace URI or keywords contain any of <paramref name="keywords"/>; a
        /// keyword prefixed with "type:" matches the names of the models' types instead. Each model
        /// is listed once. Failed requests are logged and skipped. <paramref name="authorization"/>
        /// may be null when <paramref name="client"/> already sends credentials.
        /// </summary>
        public static async Task<IReadOnlyList<CloudLibraryModelInfo>> FindAsync(
            HttpClient client,
            string baseUrl,
            AuthenticationHeaderValue authorization,
            IEnumerable<string> keywords,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(client);

            List<string> terms = SearchTerms(keywords);
            if (terms.Count == 0 || string.IsNullOrWhiteSpace(baseUrl))
            {
                return [];
            }

            string root = baseUrl.Trim().TrimEnd('/') + "/";

            // Plain and type keywords narrow each other in one request, so each kind gets its own.
            List<string> typeTerms = terms.Where(t => t.StartsWith(TypePrefix, StringComparison.Ordinal)).ToList();
            List<string> plainTerms = terms.Except(typeTerms, StringComparer.Ordinal).ToList();

            Dictionary<string, CloudLibraryModelInfo> models = new(StringComparer.Ordinal);
            foreach (List<string> group in new[] { plainTerms, typeTerms }.Where(g => g.Count > 0))
            {
                string address = root + "infomodel/find?"
                    + string.Join('&', group.Select(t => "keywords=" + Uri.EscapeDataString(t)))
                    + "&limit=" + MaxSearchResults;
                try
                {
                    using HttpRequestMessage request = new(HttpMethod.Get, address);
                    if (authorization is not null)
                    {
                        request.Headers.Authorization = authorization;
                    }

                    using HttpResponseMessage response = await client.SendAsync(request, cancellationToken).ConfigureAwait(false);
                    if (!response.IsSuccessStatusCode)
                    {
                        Log.Logger.Warning(
                            "Cloud Library search failed with HTTP {StatusCode} ({ReasonPhrase}). Keywords: {Keywords}",
                            (int)response.StatusCode,
                            response.ReasonPhrase,
                            string.Join(", ", group));
                        continue;
                    }

                    string body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                    foreach (CloudLibraryModelInfo model in ReadModelInfos(body, matchedTypeName: ReferenceEquals(group, typeTerms)))
                    {
                        models[model.NamespaceUri] = models.TryGetValue(model.NamespaceUri, out CloudLibraryModelInfo known)
                            ? Merge(known, model)
                            : model;
                    }
                }
                catch (Exception ex) when (!cancellationToken.IsCancellationRequested && ex is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException)
                {
                    Log.Logger.Warning(ex, "Cloud Library search for {Keywords} failed.", string.Join(", ", group));
                }
            }

            return [.. models.Values];
        }

        /// <summary>
        /// The keywords as the Cloud Library can search for them: letters and digits only, as it
        /// matches them as a regular expression, at least three characters, as shorter ones match
        /// nearly every model, and each once.
        /// </summary>
        public static List<string> SearchTerms(IEnumerable<string> keywords)
        {
            List<string> terms = [];
            foreach (string keyword in keywords ?? [])
            {
                if (string.IsNullOrWhiteSpace(keyword))
                {
                    continue;
                }

                string text = keyword.Trim();
                string prefix = string.Empty;
                if (text.StartsWith(TypePrefix, StringComparison.OrdinalIgnoreCase))
                {
                    prefix = TypePrefix;
                    text = text[TypePrefix.Length..];
                }

                string word = new(text.Where(char.IsLetterOrDigit).ToArray());
                string term = prefix + (prefix.Length == 0 ? word.ToLowerInvariant() : word);
                if (word.Length >= 3 && !terms.Contains(term, StringComparer.OrdinalIgnoreCase))
                {
                    terms.Add(term);
                }

                if (terms.Count == MaxSearchTerms)
                {
                    break;
                }
            }

            return terms;
        }

        /// <summary>
        /// The models of an infomodel/find payload, once per namespace URI (the Cloud Library
        /// lists every version). Only the fields needed are read, as the metadata around them
        /// changes between Cloud Library versions.
        /// </summary>
        public static List<CloudLibraryModelInfo> ReadModelInfos(string payload, bool matchedTypeName = false)
        {
            Dictionary<string, CloudLibraryModelInfo> models = new(StringComparer.Ordinal);
            if (string.IsNullOrWhiteSpace(payload) || JToken.Parse(payload) is not JArray results)
            {
                return [];
            }

            foreach (JObject result in results.OfType<JObject>())
            {
                string uri = Text(result.GetValue("nodeset", StringComparison.OrdinalIgnoreCase) is JObject nodeset
                    ? nodeset.GetValue("namespaceUri", StringComparison.OrdinalIgnoreCase)
                    : null) ?? Text(result.GetValue("nodesetNamespaceUri", StringComparison.OrdinalIgnoreCase));
                if (string.IsNullOrWhiteSpace(uri))
                {
                    continue;
                }

                List<string> keywords = result.GetValue("keywords", StringComparison.OrdinalIgnoreCase) is JArray words
                    ? words.Select(Text).Where(w => !string.IsNullOrWhiteSpace(w)).ToList()
                    : [];

                CloudLibraryModelInfo model = new(
                    uri,
                    Text(result.GetValue("title", StringComparison.OrdinalIgnoreCase)),
                    Text(result.GetValue("description", StringComparison.OrdinalIgnoreCase)),
                    keywords,
                    matchedTypeName);

                models[uri] = models.TryGetValue(uri, out CloudLibraryModelInfo known) ? Merge(known, model) : model;
            }

            return [.. models.Values];

            static string Text(JToken token) => token?.Type == JTokenType.String ? (string)token : null;
        }

        private static CloudLibraryModelInfo Merge(CloudLibraryModelInfo known, CloudLibraryModelInfo other) => known with
        {
            Title = string.IsNullOrWhiteSpace(known.Title) ? other.Title : known.Title,
            Description = string.IsNullOrWhiteSpace(known.Description) ? other.Description : known.Description,
            Keywords = [.. known.Keywords.Union(other.Keywords, StringComparer.OrdinalIgnoreCase)],
            MatchedTypeName = known.MatchedTypeName || other.MatchedTypeName,
        };
    }
}
