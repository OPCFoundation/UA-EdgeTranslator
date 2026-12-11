namespace Opc.Ua.Edge.Translator.Suggestions
{
    using Microsoft.Copilot;
    using Microsoft.Extensions.AI;
    using Opc.Ua.Edge.Translator.Models;
    using Serilog;
    using System;
    using System.Collections.Generic;
    using System.IO;
    using System.Linq;
    using System.Runtime.CompilerServices;
    using System.Runtime.InteropServices;
    using System.Threading;
    using System.Threading.Tasks;

    /// <summary>Suggests projections with an AI agent.</summary>
    public interface IProjectionAgent
    {
        /// <summary>True when the agent can run; otherwise <paramref name="reason"/> says why not.</summary>
        bool IsAvailable(out string reason);

        /// <summary>Runs the agent; its suggestions are validated against the loaded types.</summary>
        Task<ProjectionSuggestionResult> SuggestAsync(WotMappingDocument document, IProjectionEnvironment environment, IProgress<string> progress, CancellationToken cancellationToken);
    }

    /// <summary>
    /// Suggests projections with a GitHub Copilot agent (GitHub Copilot SDK). The agent works
    /// only through <see cref="ProjectionAgentTools"/>: it reads the Thing, searches the loaded
    /// types and the companion models, loads the models that fit and proposes mappings, which
    /// are validated before they are suggested. It needs a GitHub token with Copilot access
    /// (COPILOT_GITHUB_TOKEN) and the GitHub Copilot CLI (COPILOT_CLI_PATH or copilot on the PATH).
    /// </summary>
    public sealed class CopilotProjectionAgent : IProjectionAgent
    {
        public const string TokenVariable = "COPILOT_GITHUB_TOKEN";
        public const string CliPathVariable = "COPILOT_CLI_PATH";
        public const string ModelVariable = "COPILOT_MODEL";

        private const int MaxToolTurns = 40;

        private static readonly TimeSpan s_timeout = TimeSpan.FromMinutes(4);

        private const string SystemPrompt =
            "You map the properties of a W3C Web of Things Thing Description onto OPC UA companion-specification types for the UA Edge Translator.\n" +
            "Work only with the tools. Steps:\n" +
            "1. Call describe_thing and decide what kind of asset it is.\n" +
            "2. Call search_loaded_types with keywords for the asset and its properties. Call heuristic_suggestions for a starting point.\n" +
            "3. If no loaded type fits well, call search_companion_models (it searches the UA Cloud Library by title, description and keywords; add type:Name keywords to find models defining a type of that name), check the most promising models with preview_companion_model and load the best one with load_companion_model (load as few as possible), then search the loaded types again. " +
            "For production lines and machines in food, beverage or packaging (mixers, ovens, fillers, packers, wrappers, palletizers) consider PackML (http://opcfoundation.org/UA/PackML/) and the Weihenstephan Standards (http://opcfoundation.org/UA/Weihenstephan/). " +
            "For chemical, oil and gas process plants (transmitters, analyzers, valves, tanks, reactors, ISA-5.1 tags such as FT101 or PIC-201) use PA-DIM (http://opcfoundation.org/UA/PADIM/) by default.\n" +
            "4. Call propose_mapping for every property that has a good semantic match, using the exact node ids and variable or field names the tools list. Prefer one ObjectType or structure for related properties, e.g. map the phases L1, L2, L3 of one quantity onto the fields A, B, C of one structure. Do not propose weak matches.\n" +
            "Finish with one short sentence naming the asset kind and the models used.";

        public bool IsAvailable(out string reason)
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(TokenVariable)))
            {
                reason = $"Set {TokenVariable} to let a GitHub Copilot agent suggest projections.";
                return false;
            }

            if (ResolveCliPath() is null)
            {
                reason = $"The GitHub Copilot CLI was not found; install it or set {CliPathVariable}.";
                return false;
            }

            reason = null;
            return true;
        }

        public async Task<ProjectionSuggestionResult> SuggestAsync(WotMappingDocument document, IProjectionEnvironment environment, IProgress<string> progress, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(document);
            ArgumentNullException.ThrowIfNull(environment);

            string cliPath = ResolveCliPath() ?? throw new InvalidOperationException("The GitHub Copilot CLI was not found.");

            // Empty mode needs an explicit runtime data home; a throwaway one per run keeps the
            // sessions, credentials and caches of the runtime from piling up or leaking across runs.
            string baseDirectory = Path.Combine(Path.GetTempPath(), "ua-edge-translator-copilot", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(baseDirectory);
            try
            {
                return await RunAgentAsync(document, environment, progress, cliPath, baseDirectory, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                try
                {
                    Directory.Delete(baseDirectory, recursive: true);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Log.Logger.Debug(ex, "Could not delete the GitHub Copilot runtime directory {Directory}.", baseDirectory);
                }
            }
        }

        private static async Task<ProjectionSuggestionResult> RunAgentAsync(WotMappingDocument document, IProjectionEnvironment environment, IProgress<string> progress, string cliPath, string baseDirectory, CancellationToken cancellationToken)
        {
            ProjectionAgentTools tools = new(document, environment, progress);

            List<AIFunctionDeclaration> functions =
            [
                AIFunctionFactory.Create(tools.DescribeThingAsync, "describe_thing"),
                AIFunctionFactory.Create(tools.SearchLoadedTypesAsync, "search_loaded_types"),
                AIFunctionFactory.Create(tools.SearchCompanionModelsAsync, "search_companion_models"),
                AIFunctionFactory.Create(tools.PreviewCompanionModelAsync, "preview_companion_model"),
                AIFunctionFactory.Create(tools.LoadCompanionModelAsync, "load_companion_model"),
                AIFunctionFactory.Create(tools.ProposeMappingAsync, "propose_mapping"),
                AIFunctionFactory.Create(tools.HeuristicSuggestionsAsync, "heuristic_suggestions")
            ];

            progress?.Report("Starting the GitHub Copilot agent\u2026");
            CopilotClient client = new(new CopilotClientOptions
            {
                Mode = CopilotClientMode.Empty,
                Runtime = RuntimeConnection.ForSpawnedStdio(cliPath, baseDirectory: baseDirectory),
                GitHub = new ClientGitHubOptions { Token = Environment.GetEnvironmentVariable(TokenVariable) }
            });
            await using ConfiguredAsyncDisposable clientScope = client.ConfigureAwait(false);
            await client.StartAsync().ConfigureAwait(false);

            string model = CopilotModelTracker.RequestedModel();
            var session = await client.CreateSessionAsync(new CreateSessionOptions
            {
                Model = model,
                SystemMessage = new SystemMessageConfig { Mode = SystemMessageMode.Replace, Content = SystemPrompt },
                Tools = new SessionToolOptions
                {
                    Definitions = functions,
                    AvailableTools = functions.Select(f => f.Name).ToList()
                },
                Permissions = new SessionPermissionOptions { OnRequest = PermissionHandler.ApproveAll }
            }).ConfigureAwait(false);
            await using ConfiguredAsyncDisposable sessionScope = session.ConfigureAwait(false);
            using CopilotModelTracker modelTracker = await CopilotModelTracker.AttachAsync(session, model, cancellationToken).ConfigureAwait(false);

            progress?.Report($"The GitHub Copilot agent ({modelTracker.SessionModel ?? "default model"}) is analysing the Thing\u2026");
            var reply = await session.SendAndWaitAsync(
                new MessageOptions
                {
                    Prompt = $"Suggest OPC UA projections for the unmapped properties of the Thing '{document.Title}'.",
                    MaxToolTurns = MaxToolTurns
                },
                s_timeout,
                cancellationToken).ConfigureAwait(false);
            modelTracker.Complete();

            ProjectionSuggestionResult result = new()
            {
                Classification = DocumentProfile.From(document).Category?.Name,
                UnmappedCount = document.Properties.Count(p => !p.IsMapped),
                UsedCopilot = true,
                CopilotModel = modelTracker.Model
            };
            result.Suggestions.AddRange(tools.BuildSuggestions());
            result.LoadedModels.AddRange(tools.LoadedModels);

            string summary = reply?.Data?.Content?.Trim();
            if (!string.IsNullOrEmpty(summary))
            {
                result.Notes.Add("Copilot: " + summary);
            }

            return result;
        }

        /// <summary>The Copilot CLI: COPILOT_CLI_PATH when it exists, else copilot on the PATH; null when neither is found.</summary>
        public static string ResolveCliPath()
        {
            string configured = Environment.GetEnvironmentVariable(CliPathVariable)?.Trim().Trim('"');
            if (!string.IsNullOrEmpty(configured))
            {
                return File.Exists(configured) ? configured : null;
            }

            string[] names = RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? ["copilot.exe"] : ["copilot"];
            foreach (string directory in (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                foreach (string name in names)
                {
                    try
                    {
                        string candidate = Path.Combine(directory.Trim().Trim('"'), name);
                        if (File.Exists(candidate))
                        {
                            return candidate;
                        }
                    }
                    catch (ArgumentException)
                    {
                        // An invalid PATH entry.
                    }
                }
            }

            return null;
        }
    }

    /// <summary>
    /// Suggests projections for a WoT document: with the GitHub Copilot agent when it is
    /// configured, filling the properties it leaves open with the heuristic, and with the
    /// heuristic <see cref="ProjectionSuggester"/> alone otherwise or when the agent fails.
    /// </summary>
    public sealed class ProjectionSuggestionService
    {
        private readonly IProjectionEnvironment _environment;
        private readonly IProjectionAgent _agent;

        public ProjectionSuggestionService(IProjectionEnvironment environment, IProjectionAgent agent = null)
        {
            _environment = environment ?? throw new ArgumentNullException(nameof(environment));
            _agent = agent;
        }

        public async Task<ProjectionSuggestionResult> SuggestAsync(WotMappingDocument document, IProgress<string> progress = null, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(document);

            string agentNote = null;
            if (_agent != null && document.Properties.Any(p => !p.IsMapped))
            {
                if (_agent.IsAvailable(out string reason))
                {
                    try
                    {
                        ProjectionSuggestionResult agentResult = await _agent.SuggestAsync(document, _environment, progress, cancellationToken).ConfigureAwait(false);
                        if (agentResult != null && agentResult.Suggestions.Count > 0)
                        {
                            await CompleteWithHeuristicAsync(document, agentResult, cancellationToken).ConfigureAwait(false);
                            return agentResult;
                        }

                        agentNote = "The GitHub Copilot agent" + (string.IsNullOrEmpty(agentResult?.CopilotModel) ? string.Empty : $" ({agentResult.CopilotModel})") + " found no projection, so the heuristic was used.";
                        if (agentResult != null && agentResult.LoadedModels.Count > 0)
                        {
                            agentNote += $" It loaded {string.Join(", ", agentResult.LoadedModels)}.";
                        }
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                    {
                        Log.Logger.Warning(ex, "The GitHub Copilot agent could not suggest projections; using the heuristic.");
                        agentNote = "The GitHub Copilot agent failed (" + ex.Message + "), so the heuristic was used.";
                    }
                }
                else
                {
                    agentNote = reason;
                }
            }

            ProjectionSuggestionResult result = await new ProjectionSuggester(_environment).SuggestAsync(document, progress, cancellationToken).ConfigureAwait(false);
            if (agentNote != null)
            {
                result.Notes.Insert(0, agentNote);
            }

            return result;
        }

        /// <summary>Adds heuristic suggestions for the properties the agent left open and regroups the target NodeIds.</summary>
        private async Task CompleteWithHeuristicAsync(WotMappingDocument document, ProjectionSuggestionResult result, CancellationToken cancellationToken)
        {
            IReadOnlyList<MappableType> types = await _environment.GetLoadedTypesAsync(cancellationToken).ConfigureAwait(false);
            HashSet<string> covered = new(result.Suggestions.Select(s => s.PropertyName), StringComparer.Ordinal);
            List<PropertySuggestion> extra = ProjectionSuggester.Propose(document, types).Where(s => !covered.Contains(s.PropertyName)).ToList();
            if (extra.Count == 0)
            {
                return;
            }

            List<PropertySuggestion> combined = [.. result.Suggestions.Select(s => s with { NodeId = null }), .. extra.Select(s => s with { NodeId = null })];
            result.Suggestions.Clear();
            result.Suggestions.AddRange(ProjectionSuggester.AssignTargetNodeIds(document, combined));
            result.Notes.Add($"The heuristic added {extra.Count} projection(s) the agent left open.");
        }
    }
}
