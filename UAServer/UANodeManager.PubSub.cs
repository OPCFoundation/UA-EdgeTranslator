namespace Opc.Ua.Edge.Translator
{
    using Opc.Ua;
    using Opc.Ua.Edge.Translator.Historian;
    using Opc.Ua.Edge.Translator.Interfaces;
    using Opc.Ua.Edge.Translator.Models;
    using Opc.Ua.Edge.Translator.PubSub;
    using Opc.Ua.Edge.Translator.WotCon;
    using Serilog;
    using System;
    using System.Collections.Concurrent;
    using System.Collections.Generic;
    using System.Globalization;
    using System.Linq;
    using System.Threading;
    using System.Threading.Tasks;

    /// <summary>
    /// Connects Publishing and Control to the assets. Values, events and commands take the
    /// shortest way between the drivers and the broker, without an OPC UA client or service
    /// call, but obey the same rules: provisioning mode, read-only variables and DataTypes.
    /// </summary>
    public partial class UANodeManager : IPubSubDataSource
    {
        private const int MaxHistoryValues = 10000;

        // The Variables of constant properties, with the asset they belong to.
        private readonly ConcurrentDictionary<NodeId, string> _constantNodes = new();

        IServiceMessageContext IPubSubDataSource.MessageContext => Server.MessageContext;

        internal string ApplicationUri => Server.ServerUris.GetString(0);

        IReadOnlyList<string> IPubSubDataSource.GetPublishableNodes()
        {
            IEnumerable<NodeId> own = _tagIndex.Keys.Concat(_constantNodes.Keys).Concat(_eventSources.Values.Select(source => source.NodeId));
            return [.. own.Select(PublishedIdOf), .. RegistryThings.GetPublishableNodes()];
        }

        (int Assets, int PollingGroups) IPubSubDataSource.CountConnections()
        {
            int minInterval = TagPollScheduler.MinPollingIntervalFromEnvironment();
            List<int> pollingGroups = GetConnectedAssets()
                .Where(asset => asset.IsConnected)
                .Select(asset => _tags.TryGetValue(asset.Name, out List<AssetTag> tags)
                    ? tags.ToArray().Select(tag => TagPollScheduler.EffectiveIntervalMs(tag.PollingInterval, minInterval)).Distinct().Count()
                    : 0)
                .Concat(RegistryThings.CountPollingGroups())
                .ToList();
            return (pollingGroups.Count, pollingGroups.Sum(count => Math.Max(1, count)));
        }

        IEnumerable<PublishedDataSet> IPubSubDataSource.GetConstants()
        {
            if (ProvisioningGate.IsAssetAccessBlocked())
            {
                yield break;
            }

            foreach ((NodeId nodeId, string assetName) in _constantNodes)
            {
                if (Find(nodeId) is BaseVariableState variable)
                {
                    yield return CreateDataSet(assetName, variable);
                }
            }

            foreach (PublishedDataSet constant in RegistryThings.GetConstants())
            {
                yield return constant;
            }
        }

        async Task<DataValue> IPubSubDataSource.ReadAsync(NodeId nodeId, CancellationToken cancellationToken)
        {
            if (Find(nodeId) is not BaseVariableState variable || (!_tagIndex.ContainsKey(nodeId) && !_constantNodes.ContainsKey(nodeId)))
            {
                return await RegistryThings.ReadAsync(nodeId, cancellationToken).ConfigureAwait(false)
                    ?? throw NotAnAssetNode(nodeId);
            }

            Variant value = variable.WrappedValue;
            StatusCode status = variable.StatusCode;
            DateTimeUtc timestamp = variable.Timestamp;
            ServiceResult result = _tagIndex.TryGetValue(nodeId, out var indexed) && _uaProperties.ContainsKey(indexed.Tag.Name)
                ? CheckReadAccess()
                : OnReadValue(SystemContext, variable, default, default, ref value, ref status, ref timestamp);
            if (ServiceResult.IsBad(result))
            {
                throw new ServiceResultException(result);
            }

            return new DataValue(ToPublishedValue(value, variable.DataType), status, timestamp);
        }

        async Task<IReadOnlyList<DataValue>> IPubSubDataSource.ReadHistoryAsync(NodeId nodeId, DateTime start, DateTime end, CancellationToken cancellationToken)
        {
            ServiceResult access = CheckReadAccess();
            if (ServiceResult.IsBad(access))
            {
                throw new ServiceResultException(access);
            }

            if (ResolveHistoricalTag(nodeId) is not (IHistoricalAsset asset, AssetTag tag))
            {
                throw new ServiceResultException(StatusCodes.BadHistoryOperationUnsupported, "The asset of this node keeps no history.");
            }

            DateTime? from = start == DateTime.MinValue ? null : start;
            DateTime? to = end == DateTime.MinValue ? null : end;
            var values = new List<DataValue>();
            bool more = true;
            while (more)
            {
                AssetHistoryReadResult<AssetValue> page = await asset.ReadRawAsync(tag, from, to, (uint)(MaxHistoryValues + 1), false, cancellationToken).ConfigureAwait(false);
                if (StatusCode.IsBad(page.StatusCode))
                {
                    throw new ServiceResultException(page.StatusCode, $"The history cannot be read: {(StatusCode)page.StatusCode}");
                }

                // The next page starts at the time of the last value, so it repeats the values of that time.
                DateTime? last = values.Count == 0 ? null : (DateTime)values[^1].SourceTimestamp;
                int repeated = last == null ? 0 : values.Count(v => (DateTime)v.SourceTimestamp == last);
                List<DataValue> added = page.Values
                    .Select(AssetHistorianProvider.ToDataValue)
                    .Where(v => last == null || (DateTime)v.SourceTimestamp != last || --repeated < 0)
                    .ToList();
                values.AddRange(added);
                if (values.Count > MaxHistoryValues)
                {
                    throw new ServiceResultException(StatusCodes.BadResponseTooLarge, $"The history holds more than {MaxHistoryValues} values between these times. Ask for a shorter time.");
                }

                more = page.MoreData && added.Count > 0;
                from = values.Count == 0 ? from : (DateTime)values[^1].SourceTimestamp;
            }

            return values;
        }

        async Task IPubSubDataSource.WriteAsync(NodeId nodeId, Variant value, CancellationToken cancellationToken)
        {
            if (!_tagIndex.TryGetValue(nodeId, out var indexed) || Find(nodeId) is not BaseVariableState variable)
            {
                if (_constantNodes.ContainsKey(nodeId))
                {
                    throw new ServiceResultException(StatusCodes.BadNotWritable, "The value is constant.");
                }

                if (!await RegistryThings.WriteAsync(nodeId, value, cancellationToken).ConfigureAwait(false))
                {
                    throw NotAnAssetNode(nodeId);
                }

                return;
            }

            if (variable is not BaseDataVariableState dataVariable || !IsDriverWriteAllowed(dataVariable, new WriteValue()))
            {
                throw new ServiceResultException(StatusCodes.BadNotWritable, ProvisioningGate.IsAssetAccessBlocked()
                    ? "Access to UA Edge Translator is limited while in provisioning mode!"
                    : "The value is read-only.");
            }

            value = ToVariableValue(value, variable.DataType, variable.ValueRank);
            DriverWriteOutcome outcome = await WriteToDriverAsync(indexed.AssetId, indexed.Tag, value, cancellationToken).ConfigureAwait(false);
            if (outcome.Error != null)
            {
                throw new ServiceResultException(outcome.Error.StatusCode, "The asset did not accept the value.");
            }

            ApplyWrittenValue(indexed.AssetId, indexed.Tag, value);
        }

        async Task<IReadOnlyList<Variant>> IPubSubDataSource.CallAsync(NodeId objectId, NodeId methodId, IReadOnlyList<Variant> arguments, CancellationToken cancellationToken)
        {
            if (ProvisioningGate.IsAssetAccessBlocked())
            {
                throw new ServiceResultException(StatusCodes.BadUserAccessDenied, "Access to UA Edge Translator is limited while in provisioning mode!");
            }

            // Only what an asset offers can be called: its actions and the Methods of its alarms,
            // not the Methods that manage the translator.
            // A Method of an alarm may also be named by the one of its type, as in an OPC UA call.
            MethodState method = Find(methodId) as MethodState ?? (Find(objectId) as ConditionState)?.FindMethod(SystemContext, methodId);
            bool isAction = method?.OnCallMethod2Async == OnTDActionCalledAsync;
            if (!isAction && method?.Parent is not ConditionState)
            {
                return await RegistryThings.CallAsync(objectId, methodId, arguments, cancellationToken).ConfigureAwait(false)
                    ?? throw NotAnAssetNode(methodId);
            }

            if (!objectId.IsNull && method.Parent.NodeId != objectId)
            {
                throw new ServiceResultException(StatusCodes.BadMethodInvalid, "The method does not belong to this object.");
            }

            ArrayOf<Argument> declared = method.InputArguments?.Value ?? default;
            var inputs = new Variant[arguments.Count];
            for (int i = 0; i < inputs.Length; i++)
            {
                inputs[i] = !declared.IsNull && i < declared.Count
                    ? ToVariableValue(arguments[i], declared[i].DataType, declared[i].ValueRank)
                    : arguments[i];
            }

            var errors = new List<ServiceResult>();
            var outputs = new List<Variant>();
            ServiceResult result = await method.CallAsync(SystemContext, method.Parent.NodeId, new ArrayOf<Variant>(inputs), errors, outputs, cancellationToken).ConfigureAwait(false);
            if (ServiceResult.IsBad(result))
            {
                throw new ServiceResultException(result);
            }

            return outputs;
        }

        internal bool HasAsset(string assetName) => _tags.ContainsKey(assetName) || _assets.ContainsKey(assetName);

        private static ServiceResultException NotAnAssetNode(NodeId nodeId) =>
            new(StatusCodes.BadNodeIdUnknown, $"{nodeId} is not a node of an asset.");

        private static ServiceResult CheckReadAccess() => ProvisioningGate.IsAssetAccessBlocked()
            ? new ServiceResult(StatusCodes.BadNotReadable, new Ua.LocalizedText("Access to UA Edge Translator is limited while in provisioning mode!"))
            : ServiceResult.Good;

        private string PublishedIdOf(NodeId nodeId) => PublishedNodeId.Format(nodeId, Server.NamespaceUris);

        /// <summary>
        /// Updates the Variable of <paramref name="tag"/> with a value the asset accepted, and publishes it.
        /// </summary>
        private void ApplyWrittenValue(string assetId, AssetTag tag, Variant value)
        {
            if (_uaVariables.TryGetValue(tag.Name, out BaseDataVariableState variable))
            {
                variable.Value = value;
                variable.Timestamp = DateTime.UtcNow;
                variable.ClearChangeMasks(SystemContext, true);
                PublishTagValue(assetId, tag, PublishReason.Pushed);
            }
        }

        /// <summary>Publishes the current value of the Variable or Property of <paramref name="tag"/>.</summary>
        private void PublishTagValue(string assetId, AssetTag tag, PublishReason reason)
        {
            Publisher publisher = PubSubService.Current?.Publisher;
            if (publisher == null || ProvisioningGate.IsAssetAccessBlocked())
            {
                return;
            }

            BaseVariableState variable = _uaVariables.TryGetValue(tag.Name, out BaseDataVariableState dataVariable) ? dataVariable : _uaProperties.GetValueOrDefault(tag.Name);
            if (variable == null)
            {
                return;
            }

            // Several tags fill the fields of one structure: wait until they have been read.
            if (!string.IsNullOrEmpty(tag.MappedUAFieldPath))
            {
                publisher.PublishLater(PublishedIdOf(variable.NodeId), () =>
                {
                    if (!_tagIndex.ContainsKey(variable.NodeId))
                    {
                        return null;
                    }

                    lock (_tagUpdateGates.GetOrAdd(assetId, _ => new Lock()))
                    {
                        return CreateDataSet(assetId, variable);
                    }
                });
                return;
            }

            publisher.Publish(CreateDataSet(assetId, variable), reason);
        }

        private void PublishConstant(string assetName, BaseVariableState variable)
        {
            _constantNodes[variable.NodeId] = assetName;
            if (PubSubService.Current?.Publisher is Publisher publisher && !ProvisioningGate.IsAssetAccessBlocked())
            {
                publisher.Publish(CreateDataSet(assetName, variable), PublishReason.Always);
            }
        }

        private void StopPublishing(string assetName)
        {
            foreach ((NodeId nodeId, string owner) in _constantNodes)
            {
                if (owner == assetName)
                {
                    _constantNodes.TryRemove(nodeId, out _);
                }
            }

            PubSubService.Current?.Publisher?.RemoveAsset(assetName);
        }

        private PublishedDataSet CreateDataSet(string assetName, BaseVariableState variable) =>
            CreateDataSet(
                assetName,
                PublishedIdOf(variable.NodeId),
                variable.DisplayName.Text ?? variable.BrowseName.Name,
                ToPublishedValue(variable.WrappedValue, variable.DataType),
                variable.DataType,
                variable.ValueRank,
                variable.Description.Text,
                variable.StatusCode,
                (DateTime)variable.Timestamp);

        internal PublishedDataSet CreateDataSet(string assetName, string nodeId, string name, Variant value, NodeId dataType, int valueRank, string description, StatusCode status, DateTime timestamp)
        {
            if (PubSubService.Current?.Settings.IncludeAssetName == true)
            {
                name = $"{assetName}.{name}";
            }

            return new PublishedDataSet(
                assetName,
                nodeId,
                ApplicationUri,
                [new PublishedField(name, value, dataType, valueRank, description)],
                status,
                timestamp);
        }

        private void PublishAlarm(string assetId, BaseObjectState source, AlarmEvent alarm, BaseEventState reported)
        {
            if (PubSubService.Current?.Publisher is not Publisher publisher || ProvisioningGate.IsAssetAccessBlocked())
            {
                return;
            }

            var fields = new List<PublishedField>();
            void Add(string name, string value)
            {
                if (!string.IsNullOrEmpty(value))
                {
                    fields.Add(new PublishedField(name, Variant.From(value), DataTypeIds.String));
                }
            }

            bool isCondition = reported is ConditionState;
            Add("Source", alarm.Source ?? assetId);
            Add("Condition", isCondition ? alarm.ConditionName ?? alarm.Source ?? assetId : null);
            Add("Type", string.IsNullOrEmpty(alarm.EventType) ? "AlarmConditionType" : alarm.EventType);
            Add("Severity", ((EventSeverity)Math.Clamp(alarm.Severity, 0, ushort.MaxValue)).ToString());
            Add("Time", ((DateTime)reported.Time.Value).ToString("o", CultureInfo.InvariantCulture));
            Add("State", isCondition
                ? $"{(alarm.Enabled ? "Enabled" : "Disabled")}, {(alarm.Active ? "Active" : "Inactive")}, {(alarm.Acknowledged ? "Acknowledged" : "Unacknowledged")}"
                : null);
            Add("Message", alarm.Message);
            Add("Comment", alarm.Comment);

            // What a command needs to acknowledge the condition.
            Add("ConditionId", isCondition ? PublishedIdOf(reported.NodeId) : null);
            Add("EventId", isCondition ? Convert.ToBase64String(reported.EventId.Value.ToArray()) : null);

            foreach ((string name, object value) in alarm.Attributes ?? new Dictionary<string, object>())
            {
                if (!string.IsNullOrEmpty(name) && value != null && !fields.Exists(field => field.Name == name))
                {
                    fields.Add(new PublishedField(name, ToVariant(value)));
                }
            }

            publisher.PublishEvent(new PublishedDataSet(
                assetId,
                PublishedIdOf(source.NodeId),
                ApplicationUri,
                fields,
                StatusCodes.Good,
                (DateTime)reported.Time.Value,
                IsEvent: true));
        }

        // Runtime-typed value of a driver or WoT file: see the note in NodeFactory.CreateVariable.
        internal static Variant ToVariant(object value)
        {
            try
            {
                TypeInfo type = TypeInfo.Construct(value);
#pragma warning disable CS0618 // Type or member is obsolete
                return type.IsUnknown ? Variant.From(value.ToString()) : new Variant(value, type);
#pragma warning restore CS0618
            }
            catch (Exception ex) when (ex is ArgumentException or ServiceResultException)
            {
                return Variant.From(value.ToString());
            }
        }

        /// <summary>
        /// Prepares a value for a JSON message. The translator holds structures in the binary
        /// encoding, which consumers of JSON cannot read, so they are replaced by their fields.
        /// </summary>
        internal Variant ToPublishedValue(Variant value, NodeId dataType)
        {
            if (value.TryGetValue(out ExtensionObject structure) && !structure.IsNull)
            {
                return Variant.From(StructureJson.FromBinary(structure, dataType, GetStructure, Server.MessageContext));
            }

            if (value.TryGetValue(out ArrayOf<ExtensionObject> structures) && !structures.IsNull)
            {
                return Variant.From(new ArrayOf<ExtensionObject>(
                    structures.ToArray().Select(s => s.IsNull ? s : StructureJson.FromBinary(s, dataType, GetStructure, Server.MessageContext)).ToArray()));
            }

            return value;
        }

        /// <summary>
        /// Converts a value of a command to the DataType of the node it is for, or throws when
        /// that is not possible without changing the value.
        /// </summary>
        internal Variant ToVariableValue(Variant value, NodeId dataType, int valueRank)
        {
            if (GetStructure(dataType) is StructureDefinition definition)
            {
                if (value.TryGetValue(out ExtensionObject structure))
                {
                    return Variant.From(ToBinary(structure));
                }

                if (value.TryGetValue(out ArrayOf<ExtensionObject> structures) && !structures.IsNull)
                {
                    return Variant.From(new ArrayOf<ExtensionObject>(structures.ToArray().Select(ToBinary).ToArray()));
                }

                throw new ServiceResultException(StatusCodes.BadTypeMismatch, "The value must be a structure.");
            }

            ExtensionObject ToBinary(ExtensionObject structure)
            {
                if (structure.TryGetAsJson(out string json, Server.MessageContext) && !string.IsNullOrEmpty(json))
                {
                    Dictionary<string, object> fields = StructureJson.ParseFields(json, definition, GetStructure);
                    return TryEncodeStructure(dataType, fields, out ExtensionObject encoded)
                        ? encoded
                        : throw new ServiceResultException(StatusCodes.BadTypeMismatch, $"The value is not a structure of type {dataType}.");
                }

                return structure.TryGetAsBinary(out ByteString body, Server.MessageContext) && !body.IsNull
                    ? structure
                    : throw new ServiceResultException(StatusCodes.BadTypeMismatch, "The value must be a structure.");
            }

            BuiltInType target = TypeInfo.GetBuiltInType(dataType, Server.TypeTree);
            BuiltInType source = value.TypeInfo.BuiltInType;
            if (source != target && value.TypeInfo.IsScalar && TypeInfo.IsNumericType(source) && TypeInfo.IsNumericType(target))
            {
                try
                {
                    Variant converted = value.ConvertTo(target);
                    bool isExact = target is BuiltInType.Float or BuiltInType.Double
                        ? !double.IsInfinity((double)converted.ConvertToDouble()) || double.IsInfinity((double)value.ConvertToDouble())
                        : (double)converted.ConvertToDouble() == (double)value.ConvertToDouble();
                    if (isExact)
                    {
                        value = converted;
                    }
                }
                catch (Exception ex) when (ex is OverflowException or InvalidCastException or FormatException or ServiceResultException)
                {
                    Log.Logger.Debug("Value {Value} cannot be converted to {DataType}: {Reason}", value, dataType, ex.Message);
                }
            }

            TypeInfo type = TypeInfo.IsInstanceOfDataType(value, dataType, valueRank, Server.NamespaceUris, Server.TypeTree);
            return type.IsUnknown
                ? throw new ServiceResultException(StatusCodes.BadTypeMismatch, $"The value must be a {TypeInfo.GetBuiltInType(dataType, Server.TypeTree)}{(valueRank >= ValueRanks.OneDimension ? " array" : string.Empty)}.")
                : value;
        }

        private StructureDefinition GetStructure(NodeId dataType) =>
            Find(dataType) is DataTypeState type && TryGetStructureDefinition(type, out StructureDefinition definition) ? definition : null;
    }
}
