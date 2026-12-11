namespace Opc.Ua.Edge.Translator.Generation
{
    using Newtonsoft.Json.Linq;
    using System;
    using System.Collections.Generic;
    using System.IO;
    using System.Linq;
    using System.Reflection;

    /// <summary>
    /// Sample Thing Descriptions, one per protocol binding whose driver cannot browse its assets,
    /// embedded from the Samples folder. They show the GitHub Copilot agent the form layout of a
    /// binding.
    /// </summary>
    public static class BindingExamples
    {
        private const string ResourcePrefix = "BindingExamples.";
        private const string ResourceSuffix = ".td.jsonld";
        private const int MaxAffordances = 4;

        /// <summary>The schemes an example is available for.</summary>
        public static IReadOnlyList<string> Schemes { get; } = typeof(BindingExamples).Assembly
            .GetManifestResourceNames()
            .Where(n => n.StartsWith(ResourcePrefix, StringComparison.Ordinal) && n.EndsWith(ResourceSuffix, StringComparison.Ordinal))
            .Select(n => n.Substring(ResourcePrefix.Length, n.Length - ResourcePrefix.Length - ResourceSuffix.Length))
            .OrderBy(s => s, StringComparer.Ordinal)
            .ToList();

        /// <summary>
        /// The example for <paramref name="scheme"/>, cut down to a few affordances and without
        /// projection terms, or null when there is none.
        /// </summary>
        public static JObject Get(string scheme)
        {
            if (string.IsNullOrEmpty(scheme))
            {
                return null;
            }

            Assembly assembly = typeof(BindingExamples).Assembly;
            using Stream stream = assembly.GetManifestResourceStream(ResourcePrefix + scheme.ToLowerInvariant() + ResourceSuffix);
            if (stream == null)
            {
                return null;
            }

            using StreamReader reader = new(stream);
            JObject example = JObject.Parse(reader.ReadToEnd());

            foreach (string affordances in new[] { "properties", "actions", "events" })
            {
                if (example[affordances] is JObject map)
                {
                    foreach (JProperty extra in map.Properties().Skip(MaxAffordances).ToList())
                    {
                        extra.Remove();
                    }
                }
            }

            ThingDescriptionNormalizer.RemoveProjections(example);

            return example;
        }
    }
}
