namespace Opc.Ua.Edge.Translator.WotCon
{
    using global::Opc.Ua.WotCon.Bindings;
    using Opc.Ua.Edge.Translator.PubSub;
    using Serilog;
    using System;
    using System.Collections.Concurrent;
    using System.Collections.Generic;
    using System.Linq;
    using System.Threading;
    using System.Threading.Tasks;

    /// <summary>A Thing of the registry with everything of it that can be published or controlled.</summary>
    internal sealed record RegistryThing(
        string Name,
        IReadOnlyList<RegistryProperty> Properties,
        IReadOnlyList<RegistryConstant> Constants,
        IReadOnlyList<RegistryAction> Actions,
        IReadOnlyList<RegistryEvent> Events);

    /// <param name="DataType">The DataType of the property's Variable, or null when it is not known.</param>
    /// <param name="WriteForm">The form that writes the property, or null when it is read-only.</param>
    internal sealed record RegistryProperty(NodeId NodeId, string Name, string Description, NodeId DataType, int ValueRank, WotCompiledForm ReadForm, WotCompiledForm WriteForm);

    internal sealed record RegistryConstant(NodeId NodeId, string Name, string Description, NodeId DataType, int ValueRank, Variant Value);

    internal sealed record RegistryAction(NodeId ObjectId, NodeId MethodId, WotCompiledForm Form);

    internal sealed record RegistryEvent(NodeId NodeId, WotCompiledForm Form);

    /// <summary>
    /// Connects Publishing and Control to Things that only exist in the WoT Connectivity
    /// registry. The registry reads such a Thing only when a client asks for its values, so it is
    /// polled here while publishing runs. A Thing that is also onboarded as an asset is published
    /// by <see cref="UANodeManager"/> instead.
    /// </summary>
    internal sealed class RegistryThings : IAsyncDisposable
    {
        private static readonly TimeSpan s_checkInterval = TimeSpan.FromSeconds(1);
        private static readonly TimeSpan s_retryDelay = TimeSpan.FromSeconds(30);

        // The Things of every projection the registry currently runs.
        private static readonly ConcurrentDictionary<RegistryThings, byte> s_running = new();

        private readonly IAsyncDisposable _runtime;
        private readonly IWotBindingExecutor _executor;
        private readonly IReadOnlyList<RegistryThing> _things;
        private readonly ConcurrentDictionary<RegistryThing, int> _pollingGroups = new(ReferenceEqualityComparer.Instance);
        private readonly CancellationTokenSource _stopping = new();
        private readonly Task _publishing;

        /// <param name="runtime">The registry's own runtime of the projection, disposed together with this one.</param>
        public RegistryThings(IAsyncDisposable runtime, IWotBindingExecutor executor, IReadOnlyList<RegistryThing> things)
        {
            _runtime = runtime;
            _executor = executor;
            _things = things;
            s_running[this] = 0;
            _publishing = Task.WhenAll(things.Select(thing => Task.Run(() => PublishAsync(thing))));
        }

        public static IEnumerable<string> GetPublishableNodes() =>
            s_running.Keys
                .SelectMany(running => running._things)
                .Where(thing => !IsAsset(thing))
                .SelectMany(thing => thing.Properties.Select(p => p.NodeId).Concat(thing.Constants.Select(c => c.NodeId)).Concat(thing.Events.Select(e => e.NodeId)))
                .Select(PublishedIdOf);

        /// <summary>For each connected Thing that is published here, the number of groups its properties are polled in.</summary>
        public static IEnumerable<int> CountPollingGroups() => s_running.Keys.SelectMany(running => running._pollingGroups.Values);

        public static IEnumerable<PublishedDataSet> GetConstants() =>
            s_running.Keys
                .SelectMany(running => running._things)
                .Where(thing => !IsAsset(thing))
                .SelectMany(ConstantsOf);

        /// <summary>Reads a value from its asset; returns null when no Thing has the node.</summary>
        public static async Task<DataValue?> ReadAsync(NodeId nodeId, CancellationToken cancellationToken)
        {
            if (Find(thing => thing.Constants, c => c.NodeId == nodeId) is (_, RegistryConstant constant))
            {
                if (ProvisioningGate.IsAssetAccessBlocked())
                {
                    throw new ServiceResultException(StatusCodes.BadNotReadable, "Access to UA Edge Translator is limited while in provisioning mode!");
                }

                return new DataValue(constant.Value, StatusCodes.Good, DateTime.UtcNow);
            }

            if (Find(thing => thing.Properties, p => p.NodeId == nodeId) is not (RegistryThings owner, RegistryProperty property))
            {
                return null;
            }

            WotReadResult result = await owner.UseChannelAsync(property.ReadForm, channel => channel.ReadAsync(cancellationToken), cancellationToken).ConfigureAwait(false);
            return result.Success
                ? new DataValue(UANodeManager.Instance.ToPublishedValue(result.Value.WrappedValue, property.DataType), result.Status, result.Value.SourceTimestamp)
                : throw new ServiceResultException(result.Status, result.Error ?? "The value cannot be read.");
        }

        /// <summary>Writes a value to its asset; returns false when no Thing has the node.</summary>
        public static async Task<bool> WriteAsync(NodeId nodeId, Variant value, CancellationToken cancellationToken)
        {
            if (Find(thing => thing.Properties, p => p.NodeId == nodeId) is not (RegistryThings owner, RegistryProperty property))
            {
                return false;
            }

            if (property.WriteForm == null)
            {
                throw new ServiceResultException(StatusCodes.BadNotWritable, "The value is read-only.");
            }

            if (!property.DataType.IsNull)
            {
                value = UANodeManager.Instance.ToVariableValue(value, property.DataType, property.ValueRank);
            }

            WotWriteResult result = await owner.UseChannelAsync(property.WriteForm, channel => channel.WriteAsync(new DataValue(value), cancellationToken), cancellationToken).ConfigureAwait(false);
            return result.Success ? true : throw new ServiceResultException(result.Status, result.Error ?? "The asset did not accept the value.");
        }

        /// <summary>Invokes an action of an asset; returns null when no Thing has the method.</summary>
        public static async Task<IReadOnlyList<Variant>> CallAsync(NodeId objectId, NodeId methodId, IReadOnlyList<Variant> arguments, CancellationToken cancellationToken)
        {
            if (Find(thing => thing.Actions, a => a.MethodId == methodId) is not (RegistryThings owner, RegistryAction action))
            {
                return null;
            }

            if (!objectId.IsNull && action.ObjectId != objectId)
            {
                throw new ServiceResultException(StatusCodes.BadMethodInvalid, "The method does not belong to this object.");
            }

            WotInvokeResult result = await owner.UseChannelAsync(action.Form, channel => channel.InvokeAsync(arguments, cancellationToken), cancellationToken).ConfigureAwait(false);
            return StatusCode.IsBad(result.Status)
                ? throw new ServiceResultException(result.Status, result.Error ?? "The action failed.")
                : result.Outputs.Select(output => output.WrappedValue).ToList();
        }

        public async ValueTask DisposeAsync()
        {
            if (!s_running.TryRemove(this, out _))
            {
                return;
            }

            await _stopping.CancelAsync().ConfigureAwait(false);
            await _publishing.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            _stopping.Dispose();
            await _runtime.DisposeAsync().ConfigureAwait(false);
        }

        private static (RegistryThings Owner, T Item)? Find<T>(Func<RegistryThing, IEnumerable<T>> items, Func<T, bool> isMatch)
            where T : class
        {
            foreach (RegistryThings running in s_running.Keys)
            {
                if (running._things.SelectMany(items).FirstOrDefault(isMatch) is T item)
                {
                    return (running, item);
                }
            }

            return null;
        }

        private static bool IsAsset(RegistryThing thing) => UANodeManager.Instance?.HasAsset(thing.Name) != false;

        private static IEnumerable<PublishedDataSet> ConstantsOf(RegistryThing thing) =>
            thing.Constants.Select(c => UANodeManager.Instance.CreateDataSet(
                thing.Name, PublishedIdOf(c.NodeId), c.Name, c.Value, c.DataType, c.ValueRank, c.Description, StatusCodes.Good, DateTime.UtcNow));

        private static string PublishedIdOf(NodeId nodeId) => PublishedNodeId.Format(nodeId, UANodeManager.Instance.Server.NamespaceUris);

        private async Task<T> UseChannelAsync<T>(WotCompiledForm form, Func<IWotBindingChannel, ValueTask<T>> use, CancellationToken cancellationToken)
        {
            IWotBindingChannel channel = await _executor.ActivateAsync(form, null, cancellationToken).ConfigureAwait(false);
            try
            {
                return await use(channel).ConfigureAwait(false);
            }
            finally
            {
                await channel.DisposeAsync().ConfigureAwait(false);
            }
        }

        // Polls the Thing while a publisher runs and the Thing is no asset.
        private async Task PublishAsync(RegistryThing thing)
        {
            var open = new Dictionary<WotCompiledForm, (IWotBindingChannel Channel, IWotSubscription Subscription)>(ReferenceEqualityComparer.Instance);
            var retryAt = new Dictionary<WotCompiledForm, DateTime>(ReferenceEqualityComparer.Instance);
            Publisher current = null;
            try
            {
                using var timer = new PeriodicTimer(s_checkInterval);
                do
                {
                    Publisher publisher = PubSubService.Current?.Publisher;
                    if (publisher == null || IsAsset(thing))
                    {
                        _pollingGroups.TryRemove(thing, out _);
                        await CloseAsync(open).ConfigureAwait(false);
                        retryAt.Clear();
                        current = null;
                        continue;
                    }

                    if (publisher != current && !ProvisioningGate.IsAssetAccessBlocked())
                    {
                        current = publisher;
                        foreach (PublishedDataSet constant in ConstantsOf(thing))
                        {
                            publisher.Publish(constant, PublishReason.Always);
                        }
                    }

                    IEnumerable<(WotCompiledForm Form, Func<IWotBindingChannel, ValueTask<IWotSubscription>> Subscribe)> wanted = thing.Properties
                        .Select(p => (p.ReadForm, (Func<IWotBindingChannel, ValueTask<IWotSubscription>>)(channel => channel.ObserveAsync(n => Publish(thing, p, n), _stopping.Token))))
                        .Concat(thing.Events.Select(e => (e.Form, (Func<IWotBindingChannel, ValueTask<IWotSubscription>>)(channel => channel.SubscribeEventAsync(n => Publish(thing, e, n), _stopping.Token)))));
                    foreach ((WotCompiledForm form, Func<IWotBindingChannel, ValueTask<IWotSubscription>> subscribe) in wanted)
                    {
                        if (open.ContainsKey(form) || (retryAt.TryGetValue(form, out DateTime due) && DateTime.UtcNow < due))
                        {
                            continue;
                        }

                        try
                        {
                            open[form] = await SubscribeAsync(form, subscribe).ConfigureAwait(false);
                            retryAt.Remove(form);
                        }
                        catch (Exception ex) when (!_stopping.IsCancellationRequested)
                        {
                            if (!retryAt.ContainsKey(form))
                            {
                                Log.Logger.Warning("{Affordance} of {Thing} cannot be published yet: {Reason}", form.AffordanceName, thing.Name, ex.Message);
                            }

                            retryAt[form] = DateTime.UtcNow + s_retryDelay;
                        }
                    }

                    List<DriverWotBindingChannel> channels = open.Values.Select(o => o.Channel).OfType<DriverWotBindingChannel>().ToList();
                    if (channels.Any(channel => channel.IsAssetConnected))
                    {
                        _pollingGroups[thing] = channels.Select(channel => channel.PollingInterval).OfType<int>().Distinct().Count();
                    }
                    else
                    {
                        _pollingGroups.TryRemove(thing, out _);
                    }
                }
                while (await timer.WaitForNextTickAsync(_stopping.Token).ConfigureAwait(false));
            }
            catch (OperationCanceledException)
            {
                // Stopping.
            }
            finally
            {
                await CloseAsync(open).ConfigureAwait(false);
                if (!IsAsset(thing))
                {
                    PubSubService.Current?.Publisher?.RemoveAsset(thing.Name);
                }
            }
        }

        private async Task<(IWotBindingChannel Channel, IWotSubscription Subscription)> SubscribeAsync(WotCompiledForm form, Func<IWotBindingChannel, ValueTask<IWotSubscription>> subscribe)
        {
            IWotBindingChannel channel = await _executor.ActivateAsync(form, null, _stopping.Token).ConfigureAwait(false);
            try
            {
                return (channel, await subscribe(channel).ConfigureAwait(false));
            }
            catch
            {
                await channel.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }

        private static async Task CloseAsync(Dictionary<WotCompiledForm, (IWotBindingChannel Channel, IWotSubscription Subscription)> open)
        {
            foreach ((IWotBindingChannel channel, IWotSubscription subscription) in open.Values)
            {
                try
                {
                    await subscription.DisposeAsync().ConfigureAwait(false);
                    await channel.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    Log.Logger.Warning(ex, "Failed to stop publishing {Affordance}.", channel.Form.AffordanceName);
                }
            }

            open.Clear();
        }

        private static void Publish(RegistryThing thing, RegistryProperty property, WotNotification notification)
        {
            if (PubSubService.Current?.Publisher is not Publisher publisher || ProvisioningGate.IsAssetAccessBlocked())
            {
                return;
            }

            DataValue value = notification.Value;
            UANodeManager manager = UANodeManager.Instance;
            publisher.Publish(
                manager.CreateDataSet(
                    thing.Name,
                    PublishedIdOf(property.NodeId),
                    property.Name,
                    manager.ToPublishedValue(value.WrappedValue, property.DataType),
                    property.DataType,
                    property.ValueRank,
                    property.Description,
                    value.StatusCode,
                    value.SourceTimestamp == DateTimeUtc.MinValue ? DateTime.UtcNow : (DateTime)value.SourceTimestamp),
                PublishReason.Polled);
        }

        private static void Publish(RegistryThing thing, RegistryEvent source, WotNotification notification)
        {
            if (PubSubService.Current?.Publisher is not Publisher publisher || ProvisioningGate.IsAssetAccessBlocked())
            {
                return;
            }

            var fields = new List<PublishedField>();
            AddFields(fields, notification.Data, string.Empty);
            if (fields.Count == 0)
            {
                fields.Add(new PublishedField("Message", notification.Value.WrappedValue));
            }

            publisher.PublishEvent(new PublishedDataSet(
                thing.Name,
                PublishedIdOf(source.NodeId),
                UANodeManager.Instance.ApplicationUri,
                fields,
                StatusCodes.Good,
                DateTime.UtcNow,
                IsEvent: true));
        }

        private static void AddFields(List<PublishedField> fields, WotEventData data, string path)
        {
            if (data == null)
            {
                return;
            }

            if (path.Length > 0 && data.HasValue && !data.Value.WrappedValue.IsNull)
            {
                fields.Add(new PublishedField(path, data.Value.WrappedValue));
            }

            foreach ((string name, WotEventData member) in data.Members)
            {
                AddFields(fields, member, path.Length == 0 ? name : $"{path}.{name}");
            }
        }
    }
}
