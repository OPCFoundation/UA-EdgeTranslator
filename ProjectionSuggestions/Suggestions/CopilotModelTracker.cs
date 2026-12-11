namespace Opc.Ua.Edge.Translator.Suggestions
{
    using Microsoft.Copilot;
    using Serilog;
    using System;
    using System.Collections.Generic;
    using System.IO;
    using System.Linq;
    using System.Runtime.CompilerServices;
    using System.Threading;
    using System.Threading.Tasks;

    /// <summary>A model a GitHub Copilot agent ran on, and when.</summary>
    public sealed record CopilotModelInfo(string Model, string Requested, DateTimeOffset Time, string Source);

    /// <summary>
    /// Records the model a GitHub Copilot session actually runs on. COPILOT_MODEL is only a
    /// request: when it is unset the Copilot CLI picks its default, and the runtime may switch
    /// models, so the model is read from the session's assistant.usage events (the model that
    /// answered each call) and, before or without them, from the session's current model.
    /// </summary>
    public sealed class CopilotModelTracker : IDisposable
    {
        private static readonly TimeSpan s_probeTimeout = TimeSpan.FromSeconds(45);

        private readonly object _lock = new();
        private readonly List<string> _used = [];
        private readonly IDisposable _subscription;

        private CopilotModelTracker(CopilotSession session, string requested)
        {
            Requested = requested;
            _subscription = session.On<AssistantUsageEvent>(OnUsage);
        }

        /// <summary>The model of the last agent run in this process, or of the last <see cref="ProbeAsync"/>; null before either.</summary>
        public static CopilotModelInfo LastUsed { get; private set; }

        /// <summary>COPILOT_MODEL as passed to the session; null for the CLI's default.</summary>
        public string Requested { get; }

        /// <summary>The model the session reported as current when it started; null when COPILOT_MODEL is unset, as the CLI then picks its default on the first call.</summary>
        public string SessionModel { get; private set; }

        /// <summary>The models that answered the agent's calls, in order of first use.</summary>
        public IReadOnlyList<string> UsedModels
        {
            get
            {
                lock (_lock)
                {
                    return [.. _used];
                }
            }
        }

        /// <summary>The model(s) the agent ran on: those that answered its calls, else the session's current model.</summary>
        public string Model => UsedModels is { Count: > 0 } used ? string.Join(", ", used) : SessionModel;

        /// <summary>COPILOT_MODEL, trimmed; null when unset.</summary>
        public static string RequestedModel()
        {
            string model = Environment.GetEnvironmentVariable(CopilotProjectionAgent.ModelVariable);
            return string.IsNullOrWhiteSpace(model) ? null : model.Trim();
        }

        /// <summary>Starts tracking <paramref name="session"/> and reads the model it starts on.</summary>
        public static async Task<CopilotModelTracker> AttachAsync(CopilotSession session, string requested, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(session);

            CopilotModelTracker tracker = new(session, requested);
            tracker.SessionModel = await GetCurrentModelAsync(session, cancellationToken).ConfigureAwait(false);
            if (tracker.SessionModel != null)
            {
                Log.Logger.Information("The GitHub Copilot session starts on model {Model} (COPILOT_MODEL: {Requested}).", tracker.SessionModel, requested ?? "unset");
            }
            else
            {
                Log.Logger.Information("The GitHub Copilot session starts without a model; the Copilot CLI picks its default on the first call (COPILOT_MODEL: {Requested}).", requested ?? "unset");
            }

            return tracker;
        }

        /// <summary>Records the agent run as <see cref="LastUsed"/> and logs the model(s) it ran on.</summary>
        public void Complete()
        {
            string model = Model;
            if (string.IsNullOrEmpty(model))
            {
                return;
            }

            LastUsed = new CopilotModelInfo(model, Requested, DateTimeOffset.Now, "agent run");
            Log.Logger.Information("The GitHub Copilot agent ran on model {Model} (COPILOT_MODEL: {Requested}).", model, Requested ?? "unset");
        }

        /// <summary>
        /// Asks the Copilot CLI which model the agents get for the current COPILOT_MODEL and records
        /// it as <see cref="LastUsed"/>. A session only resolves the CLI's default model on its first
        /// call, so this sends a one-word prompt and reads the model that answered it.
        /// </summary>
        public static async Task<CopilotModelInfo> ProbeAsync(CancellationToken cancellationToken)
        {
            string token = Environment.GetEnvironmentVariable(CopilotProjectionAgent.TokenVariable);
            if (string.IsNullOrWhiteSpace(token))
            {
                throw new InvalidOperationException($"Set {CopilotProjectionAgent.TokenVariable} first.");
            }

            string cliPath = CopilotProjectionAgent.ResolveCliPath() ?? throw new InvalidOperationException($"The GitHub Copilot CLI was not found; install it or set {CopilotProjectionAgent.CliPathVariable}.");
            string requested = RequestedModel();
            string baseDirectory = Path.Combine(Path.GetTempPath(), "ua-edge-translator-copilot", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(baseDirectory);
            try
            {
                CopilotClient client = new(new CopilotClientOptions
                {
                    Mode = CopilotClientMode.Empty,
                    Runtime = RuntimeConnection.ForSpawnedStdio(cliPath, baseDirectory: baseDirectory),
                    GitHub = new ClientGitHubOptions { Token = token }
                });
                await using ConfiguredAsyncDisposable clientScope = client.ConfigureAwait(false);
                await client.StartAsync().ConfigureAwait(false);

                var session = await client.CreateSessionAsync(new CreateSessionOptions
                {
                    Model = requested,
                    Tools = new SessionToolOptions { AvailableTools = new List<string>() },
                    Permissions = new SessionPermissionOptions { OnRequest = PermissionHandler.ApproveAll }
                }).ConfigureAwait(false);
                await using ConfiguredAsyncDisposable sessionScope = session.ConfigureAwait(false);
                using CopilotModelTracker tracker = await AttachAsync(session, requested, cancellationToken).ConfigureAwait(false);

                var reply = await session.SendAndWaitAsync(
                    new MessageOptions { Prompt = "Reply with the single word OK.", MaxToolTurns = 1 },
                    s_probeTimeout,
                    cancellationToken).ConfigureAwait(false);

                string model = tracker.Model
                    ?? (string.IsNullOrWhiteSpace(reply?.Data?.Model) ? null : reply.Data.Model)
                    ?? await GetCurrentModelAsync(session, cancellationToken).ConfigureAwait(false)
                    ?? throw new InvalidOperationException("The GitHub Copilot CLI did not report a model.");
                LastUsed = new CopilotModelInfo(model, requested, DateTimeOffset.Now, "check");
                Log.Logger.Information("The GitHub Copilot CLI answered with model {Model} (COPILOT_MODEL: {Requested}).", model, requested ?? "unset");
                return LastUsed;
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

        public void Dispose() => _subscription?.Dispose();

        private void OnUsage(AssistantUsageEvent usage)
        {
            string model = usage?.Data?.Model;
            if (string.IsNullOrWhiteSpace(model))
            {
                return;
            }

            lock (_lock)
            {
                if (!_used.Contains(model, StringComparer.Ordinal))
                {
                    _used.Add(model);
                }
            }
        }

        private static async Task<string> GetCurrentModelAsync(CopilotSession session, CancellationToken cancellationToken)
        {
            try
            {
                var current = await session.Rpc.Model.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
                return string.IsNullOrWhiteSpace(current?.ModelId) ? null : current.ModelId;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Log.Logger.Debug(ex, "Could not read the model of the GitHub Copilot session.");
                return null;
            }
        }
    }
}
