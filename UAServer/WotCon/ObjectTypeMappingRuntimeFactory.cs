namespace Opc.Ua.Edge.Translator.WotCon
{
    using global::Opc.Ua.WotCon.Bindings;
    using global::Opc.Ua.WotCon.Server.Materialization;
    using Opc.Ua.Server;
    using Opc.Ua.Server.Fluent;
    using System;
    using System.Collections.Generic;
    using System.Collections.Immutable;
    using System.Linq;
    using System.Threading;
    using System.Threading.Tasks;
    using WoTBindingCapabilityEnum = global::Opc.Ua.WotCon.WoTBindingCapabilityEnum;

    /// <summary>
    /// Rewrites WoT Connectivity 1.02 ObjectType target mappings in the binding
    /// plans before the projection runtime wires them.
    /// </summary>
    /// <remarks>
    /// In 1.02, <c>uav:mapToType</c> naming an ObjectType plus <c>uav:mapByFieldPath</c>
    /// means "instantiate the type and map onto its child Variable". The registry reads
    /// every field path as a structure field and would wire the target as a structure,
    /// which fails for an Object. The mapping is rewritten into a whole-value mapping
    /// onto the child, which <see cref="CreatingTargetVariableResolver"/> creates.
    /// </remarks>
    internal sealed class ObjectTypeMappingRuntimeFactory : IWotProjectionBindingRuntimeFactory
    {
        private readonly IWotProjectionBindingRuntimeFactory _inner;

        private readonly CreatingTargetVariableResolver _resolver;

        private readonly ThingDescriptionCache _thingDescriptions;

        private readonly Func<string, string> _thingIdOf;

        private readonly IWotBindingExecutor _executor;

        /// <param name="thingDescriptions">
        /// Told which registry resource each wired form belongs to, so the executor
        /// can give drivers that resource's Thing Description.
        /// </param>
        /// <param name="thingIdOf">
        /// Returns the Thing id of a registry resource Xid. Used when the resource's Thing
        /// Description is not cached yet, as for a Thing materialized while it is upserted.
        /// </param>
        /// <param name="executor">Opens the connections Publishing and Control use; without it they do not serve the registry's Things.</param>
        public ObjectTypeMappingRuntimeFactory(IWotProjectionBindingRuntimeFactory inner, CreatingTargetVariableResolver resolver, ThingDescriptionCache thingDescriptions = null, Func<string, string> thingIdOf = null, IWotBindingExecutor executor = null)
        {
            _inner = inner ?? throw new ArgumentNullException(nameof(inner));
            _resolver = resolver ?? throw new ArgumentNullException(nameof(resolver));
            _thingDescriptions = thingDescriptions;
            _thingIdOf = thingIdOf;
            _executor = executor;
        }

        public async ValueTask<IAsyncDisposable> CreateAsync(INodeManagerBuilder builder, ArrayOf<WotBindingPlan> bindingPlans, CancellationToken cancellationToken = default)
        {
            MarkRegistryThings(builder);

            // The registry resolves targets synchronously; read what they need up front.
            await _resolver.PrepareAsync(bindingPlans, cancellationToken).ConfigureAwait(false);

            WotBindingPlan[] rewritten = new WotBindingPlan[bindingPlans.Count];
            for (int i = 0; i < bindingPlans.Count; i++)
            {
                await PlaceMappedTargetsAsync(builder, bindingPlans[i], cancellationToken).ConfigureAwait(false);
                var dataTypes = ShapeProperties(builder, bindingPlans[i]);
                rewritten[i] = Rewrite(bindingPlans[i]);
                RecordResource(rewritten[i], dataTypes);
            }

            IAsyncDisposable runtime = await _inner.CreateAsync(builder, new ArrayOf<WotBindingPlan>(rewritten), cancellationToken).ConfigureAwait(false);
            if (_executor == null || _thingDescriptions == null || builder.NodeManager is not AsyncCustomNodeManager manager)
            {
                return runtime;
            }

            var things = rewritten
                .Where(plan => plan != null && !plan.IsDeclarationContext)
                .Select(plan => Describe(builder, manager, plan))
                .Where(thing => thing != null)
                .ToList();
            return things.Count == 0 ? runtime : new RegistryThings(runtime, _executor, things);
        }

        /// <summary>Collects what Publishing and Control need to know of the Thing of <paramref name="plan"/>.</summary>
        private RegistryThing Describe(INodeManagerBuilder builder, AsyncCustomNodeManager manager, WotBindingPlan plan)
        {
            Models.ThingDescription td = _thingDescriptions.GetOrCreate(plan.ResourceXid, string.Empty);
            string prefix = ThingObjectPrefix(plan.ResourceXid);
            string name = string.IsNullOrEmpty(td.Name) ? td.Title : td.Name;
            if (prefix == null || string.IsNullOrEmpty(name))
            {
                return null;
            }

            List<NodeState> nodes = PredefinedNodes(manager).ToList();
            BaseObjectState thing = nodes.OfType<BaseObjectState>().FirstOrDefault(node =>
                node.NodeId.TryGetValue(out string id) && id.StartsWith(prefix, StringComparison.Ordinal));
            if (thing == null)
            {
                return null;
            }

            // What has no node of its own - an event, or a property that fills a field of a
            // structure - is published with an ID derived from the Thing's.
            thing.NodeId.TryGetValue(out string thingId);
            NodeId OwnId(string affordance) => new($"{thingId}/{affordance}", thing.NodeId.NamespaceIndex);
            T Child<T>(string affordance) where T : NodeState => nodes.OfType<T>().FirstOrDefault(node => node.BrowseName.Name == affordance && IsBelow(node, thing));

            List<WotCompiledForm> forms = plan.CompiledForms.IsDefaultOrEmpty
                ? []
                : plan.CompiledForms.Where(form => Equals(form.Binding, DriverWotBinder.BinderIdentity)).ToList();
            var properties = new List<RegistryProperty>();
            foreach (IGrouping<string, WotCompiledForm> property in forms.Where(form => form.AffordanceKind == WotAffordanceKind.Property).GroupBy(form => form.AffordanceName))
            {
                WotCompiledForm read = property.FirstOrDefault(form => form.Operation == WoTBindingCapabilityEnum.ReadProperty)
                    ?? property.FirstOrDefault(form => form.Operation == WoTBindingCapabilityEnum.ObserveProperty);
                if (read == null)
                {
                    continue;
                }

                NodeId target = ToNodeId(builder, read.TargetMapping?.TargetNodeId);
                bool isField = !string.IsNullOrEmpty(read.TargetMapping?.FieldPath);
                BaseVariableState variable = nodes.OfType<BaseVariableState>().FirstOrDefault(node => node.NodeId == target) ?? Child<BaseVariableState>(property.Key);
                NodeId dataType = _thingDescriptions.DataTypeOf(read);
                if (dataType.IsNull && !isField)
                {
                    dataType = variable?.DataType ?? MappedType(builder, read);
                }

                Models.Property definition = td.Properties?.GetValueOrDefault(property.Key);
                properties.Add(new RegistryProperty(
                    isField || (target.IsNull && variable == null) ? OwnId(property.Key) : target.IsNull ? variable.NodeId : target,
                    property.Key,
                    definition?.Description,
                    dataType,
                    definition?.Type == Models.TypeEnum.Array ? ValueRanks.OneDimension : ValueRanks.Scalar,
                    read,
                    definition?.ReadOnly == true ? null : property.FirstOrDefault(form => form.Operation == WoTBindingCapabilityEnum.WriteProperty)));
            }

            var constants = new List<RegistryConstant>();
            foreach ((string affordance, Models.Property property) in td.Properties ?? [])
            {
                if (property?.Const != null && !properties.Exists(p => p.Name == affordance)
                    && UANodeManager.TryGetConstant(property, out NodeId dataType, out bool isArray, out object value))
                {
                    constants.Add(new RegistryConstant(
                        Child<BaseVariableState>(affordance)?.NodeId ?? OwnId(affordance),
                        affordance,
                        property.Description,
                        dataType,
                        isArray ? ValueRanks.OneDimension : ValueRanks.Scalar,
                        UANodeManager.ToVariant(value)));
                }
            }

            var actions = new List<RegistryAction>();
            foreach (WotCompiledForm form in forms.Where(form => form.Operation == WoTBindingCapabilityEnum.InvokeAction))
            {
                if (Child<MethodState>(form.AffordanceName) is MethodState method)
                {
                    actions.Add(new RegistryAction(method.Parent.NodeId, method.NodeId, form));
                }
            }

            List<RegistryEvent> events = forms
                .Where(form => form.Operation == WoTBindingCapabilityEnum.SubscribeEvent)
                .Select(form => new RegistryEvent(OwnId(form.AffordanceName), form))
                .ToList();
            return new RegistryThing(name, properties, constants, actions, events);
        }

        private static bool IsBelow(NodeState node, NodeState ancestor)
        {
            NodeState parent = (node as BaseInstanceState)?.Parent;
            while (parent != null && parent.NodeId != ancestor.NodeId)
            {
                parent = (parent as BaseInstanceState)?.Parent;
            }

            return parent != null;
        }

        /// <summary>
        /// A property with a <c>uav:mapToNodeId</c> is served by its mapping target, so the
        /// target is created below the Thing that owns the property (not in the Objects
        /// folder), and the property's own projected Variable - which would never receive a
        /// value - is removed, leaving one node per mapped value under the asset.
        /// </summary>
        private async Task PlaceMappedTargetsAsync(INodeManagerBuilder builder, WotBindingPlan plan, CancellationToken cancellationToken)
        {
            if (plan == null || plan.IsDeclarationContext || plan.CompiledForms.IsDefaultOrEmpty
                || builder.NodeManager is not AsyncCustomNodeManager manager)
            {
                return;
            }

            // The registry projects each property as a Variable named after it, below the
            // Thing's Object. One projection can hold several Things with properties of the
            // same name, so only this plan's Thing is indexed: the projection encodes the
            // Thing id in the Object's NodeId. Without a known Thing nothing is touched.
            string thingObjectPrefix = ThingObjectPrefix(plan.ResourceXid);
            if (thingObjectPrefix == null)
            {
                return;
            }

            var projectedProperties = new System.Collections.Generic.Dictionary<string, BaseVariableState>(StringComparer.Ordinal);
            foreach (NodeState node in PredefinedNodes(manager))
            {
                if (node is BaseVariableState variable && variable.Parent is BaseObjectState owner
                    && owner.NodeId.TryGetValue(out string ownerId)
                    && ownerId.StartsWith(thingObjectPrefix, StringComparison.Ordinal)
                    && !variable.BrowseName.IsNull)
                {
                    projectedProperties.TryAdd(variable.BrowseName.Name, variable);
                }
            }

            var removed = new System.Collections.Generic.HashSet<NodeId>();
            foreach (WotCompiledForm form in plan.CompiledForms)
            {
                WotTargetMappingDescriptor mapping = form?.TargetMapping;
                if (mapping == null || mapping.IsEmpty || string.IsNullOrWhiteSpace(mapping.TargetNodeId)
                    || form.AffordanceKind != WotAffordanceKind.Property
                    || !projectedProperties.TryGetValue(form.AffordanceName, out BaseVariableState projected))
                {
                    continue;
                }

                // A property mapped onto itself (the default) keeps its projected Variable.
                if (projected.NodeId == ToNodeId(builder, mapping.TargetNodeId))
                {
                    continue;
                }

                NodeId owner = projected.Parent?.NodeId ?? NodeId.Null;
                if (owner.IsNull)
                {
                    continue;
                }

                _resolver.Parents[mapping.TargetNodeId] = owner;
                // An ObjectType mapping is rewritten to a child target; record its parent too.
                string rewrittenTarget = _resolver.RewriteObjectTypeMapping(mapping).TargetNodeId;
                if (!string.Equals(rewrittenTarget, mapping.TargetNodeId, StringComparison.Ordinal))
                {
                    _resolver.Parents[rewrittenTarget] = owner;
                }

                if (removed.Add(projected.NodeId))
                {
                    await manager.DeleteNodeAsync(manager.SystemContext, projected.NodeId, cancellationToken).ConfigureAwait(false);
                }
            }
        }

        /// <summary>
        /// Returns the start of the string identifier the registry gives the Object it
        /// projects for the Thing <paramref name="resourceXid"/> describes:
        /// <c>/nsu=&lt;id&gt;;</c>, with the Thing id URI-escaped. The rest is derived from the
        /// title, so only the Thing id is matched. Returns <c>null</c> when the Thing is unknown.
        /// </summary>
        private string ThingObjectPrefix(string resourceXid)
        {
            Models.ThingDescription td = _thingDescriptions?.GetOrCreate(resourceXid, string.Empty);
            string thingId = string.IsNullOrEmpty(td?.Id) ? _thingIdOf?.Invoke(resourceXid) : td.Id;
            if (string.IsNullOrEmpty(thingId))
            {
                return null;
            }

            return "/nsu=" + Uri.EscapeDataString(thingId) + ";";
        }

        /// <summary>
        /// Suffix that tells the Thing projected from the registry apart from the asset of
        /// the same name that the WoT asset connection management node manager creates.
        /// </summary>
        internal const string RegistryThingSuffix = " [xRegistry]";

        /// <summary>
        /// Marks every Thing projected into this node manager, mapped or not: the projection
        /// encodes the Thing id in the Object's NodeId as <c>/nsu=&lt;id&gt;;...</c>.
        /// </summary>
        private static void MarkRegistryThings(INodeManagerBuilder builder)
        {
            if (builder.NodeManager is not AsyncCustomNodeManager manager)
            {
                return;
            }

            foreach (NodeState node in PredefinedNodes(manager))
            {
                if (node is BaseObjectState thing && node.NodeId.TryGetValue(out string id)
                    && id.StartsWith("/nsu=", StringComparison.Ordinal))
                {
                    MarkAsRegistryThing(thing);
                }
            }
        }

        private static void MarkAsRegistryThing(BaseObjectState thing)
        {
            string text = thing.DisplayName.Text ?? thing.BrowseName.Name;
            if (string.IsNullOrEmpty(text) || text.EndsWith(RegistryThingSuffix, StringComparison.Ordinal))
            {
                return;
            }

            thing.DisplayName = new LocalizedText(thing.DisplayName.Locale, text + RegistryThingSuffix);
        }

        /// <summary>
        /// The registry projects every property as a scalar Variable. A property whose
        /// data schema is an <c>array</c> holds a whole array, so its Variable is made
        /// one-dimensional (of the <c>items</c> type, sized by <c>maxItems</c>) before the
        /// runtime wires it; otherwise writes of the array are rejected as type mismatches.
        /// A property without a <c>uav:mapToType</c> gets the DataType of its WoT type,
        /// as the WoT 1.02 asset does (see <see cref="WotTypeMapping"/>).
        /// </summary>
        /// <returns>The DataType, by property name, that driver values are converted to.</returns>
        private System.Collections.Generic.Dictionary<string, NodeId> ShapeProperties(INodeManagerBuilder builder, WotBindingPlan plan)
        {
            var dataTypes = new System.Collections.Generic.Dictionary<string, NodeId>(StringComparer.Ordinal);
            if (plan == null || plan.IsDeclarationContext || plan.CompiledForms.IsDefaultOrEmpty
                || builder.NodeManager is not AsyncCustomNodeManager manager)
            {
                return dataTypes;
            }

            Models.ThingDescription td = _thingDescriptions?.GetOrCreate(plan.ResourceXid, string.Empty);
            if (td?.Properties == null)
            {
                return dataTypes;
            }

            var shaped = new System.Collections.Generic.HashSet<string>(StringComparer.Ordinal);
            foreach (WotCompiledForm form in plan.CompiledForms)
            {
                if (form?.AffordanceKind != WotAffordanceKind.Property
                    || !td.Properties.TryGetValue(form.AffordanceName, out Models.Property property)
                    || !shaped.Add(form.AffordanceName))
                {
                    continue;
                }

                bool isArray = property.Type == Models.TypeEnum.Array;
                bool isMapped = !string.IsNullOrEmpty(form.TargetMapping?.TargetTypeNodeId);
                bool isField = !string.IsNullOrEmpty(form.TargetMapping?.FieldPath);
                NodeId mappedType = MappedType(builder, form);
                bool isElementary = WotTypeMapping.IsElementaryDataType(mappedType, builder.Context.TypeTable);
                if (!isArray && (isField || (isMapped && !isElementary)))
                {
                    continue;
                }

                // The elements of an array of structures have the mapped structure DataType.
                NodeId dataType = isElementary || (property.Items?.Type == Models.TypeEnum.Object && !mappedType.IsNull)
                    ? mappedType
                    : WotTypeMapping.ToDataType(property);
                if (!isField && (!isMapped || isElementary))
                {
                    dataTypes[form.AffordanceName] = dataType;
                    if (!string.IsNullOrWhiteSpace(form.TargetMapping?.TargetNodeId))
                    {
                        _resolver.ValueTypes[form.TargetMapping.TargetNodeId] = (dataType, isArray ? ValueRanks.OneDimension : ValueRanks.Scalar);
                    }
                }

                foreach (NodeState node in PredefinedNodes(manager))
                {
                    if (node is not BaseVariableState variable || !IsTarget(builder, variable, form))
                    {
                        continue;
                    }

                    if (isArray)
                    {
                        variable.DataType = dataType;
                        variable.ValueRank = ValueRanks.OneDimension;
                        variable.ArrayDimensions = property.MaxItems is int length && length > 0
                            ? new ArrayOf<uint>(new[] { (uint)length })
                            : default;
                    }
                    else if (IsProjectedDefault(variable.DataType))
                    {
                        variable.DataType = dataType;
                    }
                    else if (variable.DataType != dataType)
                    {
                        // An existing target that declares a specific DataType keeps it.
                        dataTypes.Remove(form.AffordanceName);
                    }
                }
            }

            return dataTypes;
        }

        /// <summary>
        /// The abstract DataTypes the registry projects <c>number</c>, <c>integer</c> and untyped properties with.
        /// </summary>
        private static bool IsProjectedDefault(NodeId dataType) =>
            dataType.IsNull || dataType == DataTypeIds.Number || dataType == DataTypeIds.Integer || dataType == DataTypeIds.BaseDataType;

        /// <summary>
        /// True when <paramref name="variable"/> is the one <paramref name="form"/> feeds:
        /// its authored <c>uav:mapToNodeId</c> target, which the import maps every
        /// property to.
        /// </summary>
        private static bool IsTarget(INodeManagerBuilder builder, BaseVariableState variable, WotCompiledForm form)
        {
            string target = form.TargetMapping?.TargetNodeId;
            if (string.IsNullOrWhiteSpace(target))
            {
                return false;
            }

            try
            {
                return variable.NodeId == ExpandedNodeId.ToNodeId(ExpandedNodeId.Parse(target, builder.Context.NamespaceUris), builder.Context.NamespaceUris);
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
            {
                return false;
            }
        }

        /// <summary>
        /// The type the mapping's <c>uav:mapToType</c> names, or <see cref="NodeId.Null"/> without a resolvable one.
        /// </summary>
        private static NodeId MappedType(INodeManagerBuilder builder, WotCompiledForm form)
        {
            string typeId = form.TargetMapping?.TargetTypeNodeId;
            if (string.IsNullOrWhiteSpace(typeId))
            {
                return NodeId.Null;
            }

            try
            {
                return ExpandedNodeId.ToNodeId(ExpandedNodeId.Parse(typeId, builder.Context.NamespaceUris), builder.Context.NamespaceUris);
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
            {
                return NodeId.Null;
            }
        }

        internal static IEnumerable<NodeState> PredefinedNodes(AsyncCustomNodeManager manager)
        {
            if (typeof(AsyncCustomNodeManager).GetProperty("PredefinedNodes", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public)?.GetValue(manager)
                is not System.Collections.IEnumerable entries)
            {
                yield break;
            }

            foreach (object entry in entries)
            {
                NodeState node = entry as NodeState ?? entry.GetType().GetProperty("Value")?.GetValue(entry) as NodeState;
                if (node != null)
                {
                    yield return node;
                }
            }
        }

        private static NodeId ToNodeId(INodeManagerBuilder builder, string text)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                return NodeId.Null;
            }

            try
            {
                return ExpandedNodeId.ToNodeId(ExpandedNodeId.Parse(text), builder.Context.NamespaceUris);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                return NodeId.Null;
            }
        }

        /// <summary>
        /// Records the plan's registry resource, and the DataType of its property, against each
        /// of its final compiled forms; the runtime opens channels with exactly these instances.
        /// </summary>
        private void RecordResource(WotBindingPlan plan, System.Collections.Generic.Dictionary<string, NodeId> dataTypes)
        {
            if (_thingDescriptions == null || plan == null || plan.CompiledForms.IsDefaultOrEmpty)
            {
                return;
            }

            foreach (WotCompiledForm form in plan.CompiledForms)
            {
                _thingDescriptions.SetResource(form, plan.ResourceXid);
                if (form.AffordanceKind == WotAffordanceKind.Property && dataTypes.TryGetValue(form.AffordanceName, out NodeId dataType))
                {
                    _thingDescriptions.SetDataType(form, dataType);
                }
            }
        }

        private WotBindingPlan Rewrite(WotBindingPlan plan)
        {
            if (plan == null || plan.CompiledForms.IsDefaultOrEmpty)
            {
                return plan;
            }

            bool changed = false;
            ImmutableArray<WotCompiledForm>.Builder forms = ImmutableArray.CreateBuilder<WotCompiledForm>(plan.CompiledForms.Length);
            foreach (WotCompiledForm form in plan.CompiledForms)
            {
                WotCompiledForm result = form;

                WotTargetMappingDescriptor mapping = _resolver.RewriteObjectTypeMapping(form.TargetMapping);
                if (!ReferenceEquals(mapping, form.TargetMapping))
                {
                    result = result.WithTargetMapping(mapping);
                }

                if (IsObserveSharingReadForm(plan, form))
                {
                    result = WithJsonPointer(result, form.JsonPointer + ObservePointerSuffix);
                }

                changed |= !ReferenceEquals(result, form);
                forms.Add(result);
            }

            if (!changed)
            {
                return plan;
            }

            return new WotBindingPlan(plan.ResourceXid, plan.Capabilities, forms.MoveToImmutable(), plan.UnsupportedForms, plan.Diagnostics)
                .WithProjectedAffordances(plan.ProjectedAffordances)
                .WithDeclarationContext(plan.IsDeclarationContext);
        }

        private const string ObservePointerSuffix = "/op";

        /// <summary>
        /// Whether <paramref name="form"/> is the <c>observeproperty</c> half of a driver
        /// form that also serves <c>readproperty</c>, which is how most Thing Descriptions
        /// author an observable property.
        /// </summary>
        /// <remarks>
        /// The registry treats an observe form that shares its authored form (JSON
        /// Pointer) with the read form as served by the read handler and wires no
        /// observation for it. Driver reads only run on demand, and the projection's
        /// monitored items are not sampled, so a subscriber got the initial value and no
        /// update after it. A distinct pointer makes the registry wire the observe form,
        /// whose driver channel polls the asset and pushes each value to subscribers.
        /// </remarks>
        private static bool IsObserveSharingReadForm(WotBindingPlan plan, WotCompiledForm form)
        {
            if (form.Operation != WoTBindingCapabilityEnum.ObserveProperty
                || !Equals(form.Binding, DriverWotBinder.BinderIdentity)
                || string.IsNullOrEmpty(form.JsonPointer))
            {
                return false;
            }

            foreach (WotCompiledForm other in plan.CompiledForms)
            {
                if (other.Operation == WoTBindingCapabilityEnum.ReadProperty
                    && other.AffordanceKind == form.AffordanceKind
                    && string.Equals(other.AffordanceName, form.AffordanceName, StringComparison.Ordinal)
                    && string.Equals(other.JsonPointer, form.JsonPointer, StringComparison.Ordinal))
                {
                    return true;
                }
            }

            return false;
        }

        private static WotCompiledForm WithJsonPointer(WotCompiledForm form, string jsonPointer)
        {
            return new WotCompiledForm(
                form.Binding,
                form.AffordanceKind,
                form.AffordanceName,
                jsonPointer,
                form.Operation,
                form.OpToken,
                form.Endpoint,
                form.Addressing,
                form.OperationInfo,
                form.Payload,
                form.Security,
                form.IsExecutable,
                form.TargetMapping,
                form.EventSelection,
                form.SecurityFloor);
        }
    }
}
