namespace Opc.Ua.Edge.Translator.WotCon
{
    using global::Opc.Ua.WotCon.Bindings;
    using Opc.Ua.Edge.Translator.Interfaces;
    using Opc.Ua.Edge.Translator.Models;
    using Serilog;
    using System;
    using System.Collections.Generic;
    using System.Threading;
    using System.Threading.Tasks;

    /// <summary>
    /// One planned form bound to a connected <see cref="IAsset"/>. Translates
    /// between the OPC UA value model and the CLR values drivers exchange, and
    /// enforces provisioning mode exactly as the WoT v1.02 node manager does.
    /// </summary>
    internal sealed class DriverWotBindingChannel : IWotBindingChannel
    {
        private const string ProvisioningMessage = "Access to UA Edge Translator is limited while in provisioning mode!";

        private readonly IAsset _asset;

        private readonly AssetTag _tag;

        private readonly string _assetName;

        private readonly Func<bool> _isAssetAccessBlocked;

        private Func<ValueTask> _release;

        // The DataType values of the property are converted to; null leaves them as the driver returns them.
        private readonly NodeId _dataType;

        /// <param name="release">
        /// Returns this channel's reference to the shared asset connection; called once,
        /// when the channel is disposed.
        /// </param>
        /// <param name="dataType">The DataType of the Variable a property channel feeds, when it is known.</param>
        public DriverWotBindingChannel(WotCompiledForm form, IAsset asset, AssetTag tag, string assetName, Func<bool> isAssetAccessBlocked, Func<ValueTask> release = null, NodeId dataType = default)
        {
            Form = form;
            _dataType = dataType;
            _asset = asset;
            _release = release;
            _tag = tag;
            _assetName = assetName;
            _isAssetAccessBlocked = isAssetAccessBlocked ?? throw new ArgumentNullException(nameof(isAssetAccessBlocked));
        }

        public WotCompiledForm Form { get; }

        public bool IsAssetConnected
        {
            get
            {
                try
                {
                    return _asset.IsConnected;
                }
                catch (Exception ex)
                {
                    Log.Logger.Debug(ex, "Failed to read the connection state of asset {AssetId}", _assetName);
                    return false;
                }
            }
        }

        /// <summary>The milliseconds between two readings of the property, or null for an action or event.</summary>
        public int? PollingInterval => _tag == null ? null : TagPollScheduler.EffectiveIntervalMs(_tag.PollingInterval, TagPollScheduler.MinPollingIntervalFromEnvironment());

        public async ValueTask<WotReadResult> ReadAsync(CancellationToken cancellationToken = default)
        {
            if (_isAssetAccessBlocked())
            {
                return new WotReadResult(StatusCodes.BadNotReadable, DataValue.FromStatusCode(StatusCodes.BadNotReadable), ProvisioningMessage);
            }

            if (!WotAssetReconnector.IsAttemptDue(_asset))
            {
                // Inside a reconnect backoff window: don't hammer the asset.
                return new WotReadResult(StatusCodes.BadDataUnavailable, DataValue.FromStatusCode(StatusCodes.BadDataUnavailable));
            }

            try
            {
                Program.Telemetry?.TagReads.Add(1);
                object value = await _asset.ReadAsync(_tag, cancellationToken).ConfigureAwait(false);
                if (!_asset.IsConnected)
                {
                    Program.Telemetry?.TagReadErrors.Add(1);
                    await WotAssetReconnector.TryReconnectAsync(_asset, _assetName, cancellationToken).ConfigureAwait(false);
                    return new WotReadResult(StatusCodes.BadDataUnavailable, DataValue.FromStatusCode(StatusCodes.BadDataUnavailable));
                }

                WotAssetReconnector.Reset(_asset);
                return ToReadResult(value);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Program.Telemetry?.TagReadErrors.Add(1);
                Log.Logger.Error(ex, "Failed to read tag: {TagName}, Asset: {AssetId}", _tag?.Name, _assetName);
                await WotAssetReconnector.TryReconnectAsync(_asset, _assetName, cancellationToken).ConfigureAwait(false);
                return new WotReadResult(StatusCodes.BadDataUnavailable, DataValue.FromStatusCode(StatusCodes.BadDataUnavailable));
            }
        }

        // Converts a value the driver read or pushed to the OPC UA value model.
        private WotReadResult ToReadResult(object value)
        {
            // OPC DA and HDA report a quality and source timestamp with each value.
            value = AssetValue.Unwrap(value, out uint? quality, out DateTime? sourceTimestamp);
            if (quality is uint badQuality && StatusCode.IsBad(badQuality))
            {
                return new WotReadResult(badQuality, new DataValue(Variant.Null, badQuality, sourceTimestamp ?? DateTime.UtcNow));
            }

            // A structure tag (such as a Rockwell UDT) comes back as its decoded fields.
            // A Variant cannot hold a dictionary, so it is encoded as the structure
            // the property is mapped to; without that the read fails silently.
            if (UANodeManager.IsStructureArray(value))
            {
                return ReadStructureArray((System.Collections.IEnumerable)value);
            }

            if (value is IDictionary<string, object> fields)
            {
                return ReadStructure(fields);
            }

            if (!WotTypeMapping.TryConvert(value, _dataType, out object converted))
            {
                Log.Logger.Debug("Value of tag {TagName} on asset {AssetId} cannot be represented as {DataType}.", _tag?.Name, _assetName, _dataType);
                return new WotReadResult(StatusCodes.BadTypeMismatch, DataValue.FromStatusCode(StatusCodes.BadTypeMismatch));
            }

            value = converted;

            return WithServerContext(new WotReadResult(
                quality ?? StatusCodes.Good,
                new DataValue(ToVariant(value), quality ?? StatusCodes.Good, sourceTimestamp ?? DateTime.UtcNow)));
        }

        public async ValueTask<WotWriteResult> WriteAsync(DataValue value, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(value);

            if (_isAssetAccessBlocked())
            {
                return new WotWriteResult(StatusCodes.BadNotWritable, ProvisioningMessage);
            }

            if (!WotAssetReconnector.IsAttemptDue(_asset))
            {
                return new WotWriteResult(StatusCodes.BadDataUnavailable);
            }

            try
            {
                Program.Telemetry?.TagWrites.Add(1);
                await _asset.WriteAsync(_tag, VariantConversion.ToClrValue(value.WrappedValue), cancellationToken).ConfigureAwait(false);
                if (!_asset.IsConnected)
                {
                    await WotAssetReconnector.TryReconnectAsync(_asset, _assetName, cancellationToken).ConfigureAwait(false);
                    return new WotWriteResult(StatusCodes.BadDataUnavailable);
                }

                WotAssetReconnector.Reset(_asset);
                return new WotWriteResult(StatusCodes.Good);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Program.Telemetry?.TagWriteErrors.Add(1);
                Log.Logger.Error(ex, "Failed to write value for tag: {TagName}", _tag?.Name);
                await WotAssetReconnector.TryReconnectAsync(_asset, _assetName, cancellationToken).ConfigureAwait(false);
                return new WotWriteResult(StatusCodes.BadDataUnavailable);
            }
        }

        public async ValueTask<WotInvokeResult> InvokeAsync(IReadOnlyList<Variant> inputs, CancellationToken cancellationToken = default)
        {
            if (_isAssetAccessBlocked())
            {
                return new WotInvokeResult(StatusCodes.BadUserAccessDenied, null, ProvisioningMessage);
            }

            try
            {
                List<object> driverInputs = new(inputs?.Count ?? 0);
                if (inputs != null)
                {
                    foreach (Variant input in inputs)
                    {
                        driverInputs.Add(VariantConversion.ToClrValue(input));
                    }
                }

                // Drivers identify the action by the method's browse name and the
                // asset by its parent, exactly as the WoT v1.02 node manager presented it.
                BaseObjectState parent = new(null) { BrowseName = new QualifiedName(_assetName) };
                MethodState method = new(parent) { BrowseName = new QualifiedName(Form.AffordanceName) };

                // The v1.02 node manager hands drivers the action's forms on Handle; drivers
                // such as Matter read their action addressing (cluster, timed command) there.
                method.Handle = ActionForms();

                AssetActionResult result = await _asset.ExecuteActionAsync(method, driverInputs, cancellationToken).ConfigureAwait(false);

                List<DataValue> outputs = new();
                if (result?.Outputs != null)
                {
                    foreach (object output in result.Outputs)
                    {
                        outputs.Add(new DataValue(ToVariant(output)));
                    }
                }

                string status = result?.Status;
                if (status == null)
                {
                    return new WotInvokeResult(StatusCodes.Uncertain, outputs, "no result");
                }

                // Drivers that report success with an arbitrary message say so explicitly;
                // otherwise only "ok"/"success" count as success, as in the v1.02 manager.
                return result.IsSuccess
                    ? new WotInvokeResult(StatusCodes.Good, outputs)
                    : new WotInvokeResult(StatusCodes.Bad, outputs, status);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Log.Logger.Error(ex, "Failed to execute action on asset: {AssetId}", _assetName);
                return new WotInvokeResult(StatusCodes.BadInternalError);
            }
        }

        /// <summary>
        /// The action's form in the shape the v1.02 node manager put on <c>MethodState.Handle</c>.
        /// </summary>
        private List<GenericForm> ActionForms()
        {
            if (Form?.Addressing?.Metadata == null
                || !Form.Addressing.Metadata.TryGetValue(DriverWotBinder.FormMetadataKey, out string raw)
                || string.IsNullOrEmpty(raw))
            {
                return new List<GenericForm>();
            }

            GenericForm form = Newtonsoft.Json.JsonConvert.DeserializeObject<GenericForm>(raw);
            return form == null ? new List<GenericForm>() : new List<GenericForm> { form };
        }

        public ValueTask<IWotSubscription> ObserveAsync(Action<WotNotification> onNotification, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(onNotification);

            int pollingInterval = TagPollScheduler.EffectiveIntervalMs(_tag?.PollingInterval ?? 0, TagPollScheduler.MinPollingIntervalFromEnvironment());
            TimeSpan interval = TimeSpan.FromMilliseconds(pollingInterval);

            // Polled and pushed notifications arrive on different threads; deliver them one at a time.
            Lock notificationGate = new();
            void Notify(WotReadResult result)
            {
                WotNotification notification = new(result.Value);
                lock (notificationGate)
                {
                    onNotification(result.Context == null ? notification : notification.WithContext(result.Context));
                }
            }

            IWotSubscription subscription = new PollingWotSubscription(Form, async token =>
            {
                WotReadResult result = await ReadAsync(token).ConfigureAwait(false);
                Notify(result);
                return result.Success;
            }, interval);

            // A driver that pushes value changes (such as BACnet change of value) notifies at once;
            // polling stays as the fallback and refresh.
            if (_asset is IObservableAsset observableAsset && _tag != null)
            {
                subscription = new PushedWotSubscription(subscription, observableAsset, (_, e) =>
                {
                    if (!ReferenceEquals(e?.Tag, _tag) || _isAssetAccessBlocked() || !_asset.IsConnected)
                    {
                        return;
                    }

                    try
                    {
                        Notify(ToReadResult(e.Value));
                    }
                    catch (Exception ex)
                    {
                        Log.Logger.Warning(ex, "Failed to forward a pushed value of tag {TagName}, Asset: {AssetId}", _tag.Name, _assetName);
                    }
                });
            }

            return new ValueTask<IWotSubscription>(subscription);
        }

        /// <summary>A polling subscription that also forwards the values the asset pushes.</summary>
        private sealed class PushedWotSubscription : IWotSubscription
        {
            private readonly IWotSubscription _polling;

            private readonly IObservableAsset _asset;

            private EventHandler<AssetTagValueChangedEventArgs> _handler;

            public PushedWotSubscription(IWotSubscription polling, IObservableAsset asset, EventHandler<AssetTagValueChangedEventArgs> handler)
            {
                _polling = polling;
                _asset = asset;
                _handler = handler;
                _asset.TagValueChanged += handler;
            }

            public WotCompiledForm Form => _polling.Form;

            public ValueTask DisposeAsync()
            {
                EventHandler<AssetTagValueChangedEventArgs> handler = Interlocked.Exchange(ref _handler, null);
                if (handler != null)
                {
                    _asset.TagValueChanged -= handler;
                }

                return _polling.DisposeAsync();
            }
        }

        public ValueTask<IWotSubscription> SubscribeEventAsync(Action<WotNotification> onEvent, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(onEvent);

            // Only drivers that push events can serve subscribeevent. Reporting the
            // missing capability as a failure (rather than an empty stream) lets the
            // registry raise a WoTBindingFailureEvent, as WoT-Con 1.1 requires for an
            // operation the binding does not support.
            if (_asset is not IEventingAsset eventingAsset)
            {
                throw new ServiceResultException(StatusCodes.BadNotSupported,
                    $"The protocol driver for asset '{_assetName}' does not support subscribeevent.");
            }

            if (_isAssetAccessBlocked())
            {
                throw new ServiceResultException(StatusCodes.BadUserAccessDenied, ProvisioningMessage);
            }

            return new ValueTask<IWotSubscription>(new DriverEventSubscription(Form, eventingAsset, onEvent, _assetName));
        }

        public ValueTask DisposeAsync()
        {
            // The asset is shared across channels; release this channel's reference so
            // the executor disconnects it once no channel uses it.
            Func<ValueTask> release = Interlocked.Exchange(ref _release, null);
            return release?.Invoke() ?? default;
        }

        private WotReadResult ReadStructureArray(System.Collections.IEnumerable elements)
        {
            string typeId = Form?.TargetMapping?.TargetTypeNodeId;
            UANodeManager nodeManager = UANodeManager.Instance;
            if (!string.IsNullOrEmpty(typeId) && nodeManager != null)
            {
                NodeId dataTypeId = ExpandedNodeId.ToNodeId(ExpandedNodeId.Parse(typeId), nodeManager.Server.NamespaceUris);
                if (nodeManager.TryEncodeStructureArray(dataTypeId, elements, out ExtensionObject[] encoded, decoded: true))
                {
                    return WithServerContext(new WotReadResult(StatusCodes.Good, new DataValue(Variant.From(new ArrayOf<ExtensionObject>(encoded)), StatusCodes.Good, DateTime.UtcNow)));
                }
            }

            Log.Logger.Warning("Structure array value of tag {TagName} on asset {AssetId} cannot be encoded as type {Type}.", _tag?.Name, _assetName, typeId);
            return new WotReadResult(StatusCodes.BadTypeMismatch, DataValue.FromStatusCode(StatusCodes.BadTypeMismatch));
        }

        private WotReadResult ReadStructure(IDictionary<string, object> fields)
        {
            string typeId = Form?.TargetMapping?.TargetTypeNodeId;
            UANodeManager nodeManager = UANodeManager.Instance;
            if (!string.IsNullOrEmpty(typeId) && nodeManager != null)
            {
                NodeId dataTypeId = ExpandedNodeId.ToNodeId(ExpandedNodeId.Parse(typeId), nodeManager.Server.NamespaceUris);
                if (nodeManager.TryEncodeStructure(dataTypeId, fields, out ExtensionObject encoded, decoded: true))
                {
                    return WithServerContext(new WotReadResult(StatusCodes.Good, new DataValue(new Variant(encoded), StatusCodes.Good, DateTime.UtcNow)));
                }
            }

            Log.Logger.Warning("Structure value of tag {TagName} on asset {AssetId} cannot be encoded as type {Type}.", _tag?.Name, _assetName, typeId);
            return new WotReadResult(StatusCodes.BadTypeMismatch, DataValue.FromStatusCode(StatusCodes.BadTypeMismatch));
        }

        /// <summary>
        /// Tags a read result with the server's namespace and encoding context. The
        /// registry translates values that can carry namespace indexes (structures,
        /// NodeIds, ...) from that context, and rejects them without one.
        /// </summary>
        private static WotReadResult WithServerContext(WotReadResult result)
        {
            IServiceMessageContext context = UANodeManager.Instance?.Server?.MessageContext;
            return context == null ? result : result.WithContext(context);
        }

        private static Variant ToVariant(object value)
        {
            if (value is TimeSpan ts)
            {
                value = ts.TotalMilliseconds;
            }
            else if (value is DateTimeOffset dto)
            {
                value = dto.UtcDateTime;
            }

            // Runtime-typed southbound value: see the note in NodeFactory.CreateVariable.
#pragma warning disable CS0618 // Type or member is obsolete
            return new Variant(value, TypeInfo.Construct(value));
#pragma warning restore CS0618
        }
    }
}
