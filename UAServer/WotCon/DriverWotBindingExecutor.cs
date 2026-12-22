namespace Opc.Ua.Edge.Translator.WotCon
{
    using global::Opc.Ua.WotCon.Bindings;
    using Opc.Ua.Edge.Translator.Interfaces;
    using Opc.Ua.Edge.Translator.Models;
    using Opc.Ua.Edge.Translator.ProtocolDrivers;
    using Serilog;
    using System;
    using System.Collections.Concurrent;
    using System.Collections.Generic;
    using System.Threading;
    using System.Threading.Tasks;

    /// <summary>
    /// Executes forms planned by <see cref="DriverWotBinder"/> on the protocol
    /// drivers loaded by UA Edge Translator.
    /// </summary>
    /// <remarks>
    /// Drivers connect per asset, not per form, so one connected
    /// <see cref="IAsset"/> is shared by every channel that targets the same device,
    /// and with the WoT v1.02 asset onboarded from the same WoT file, through
    /// <see cref="SharedAssetConnections"/>. Drivers parse their own form vocabulary
    /// and some need the whole Thing Description to do so;
    /// <see cref="ThingDescriptionCache"/> supplies it.
    /// </remarks>
    public sealed class DriverWotBindingExecutor : IWotBindingExecutor, IAsyncDisposable
    {
        private readonly ProtocolDriverRegistry _drivers;

        private readonly ThingDescriptionCache _thingDescriptions;

        private readonly SharedAssetConnections _connections;

        // The leases held by this executor's channels, released on dispose.
        private readonly HashSet<SharedAssetConnections.Lease> _leases = new();

        private readonly object _gate = new();

        private readonly Func<bool> _isAssetAccessBlocked;

        public DriverWotBindingExecutor(
            ProtocolDriverRegistry drivers,
            ThingDescriptionCache thingDescriptions,
            Func<bool> isAssetAccessBlocked = null,
            SharedAssetConnections connections = null)
        {
            _drivers = drivers ?? throw new ArgumentNullException(nameof(drivers));
            _thingDescriptions = thingDescriptions ?? throw new ArgumentNullException(nameof(thingDescriptions));
            _isAssetAccessBlocked = isAssetAccessBlocked ?? ProvisioningGate.IsAssetAccessBlocked;
            _connections = connections ?? SharedAssetConnections.Instance;
        }

        public WotBindingIdentity Identity => DriverWotBinder.BinderIdentity;

        public bool CanExecute(WotCompiledForm form)
        {
            return form is not null && string.Equals(form.Binding.Id, Identity.Id, StringComparison.Ordinal);
        }

        public async ValueTask<IWotBindingChannel> ActivateAsync(
            WotCompiledForm form, WotExecutorContext context, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(form);

            string baseUri = form.Endpoint.BaseUri;

            // The registry validated the endpoint, but only by comparing host names
            // literally; reject equivalent spellings of a blocked address too.
            AssetEndpointPolicy.ThrowIfBlocked(baseUri);
            AssetEndpointPolicy.ThrowIfBlocked(form.Addressing.Target);

            if (!_drivers.TryGetByUri(baseUri, out IProtocolDriver driver))
            {
                throw new InvalidOperationException($"No protocol driver is loaded for '{baseUri}'.");
            }

            // Look the TD up by the registry resource the form was planned for: several
            // resources may share one base. The connection itself is still per base.
            ThingDescription td = _thingDescriptions.GetOrCreate(_thingDescriptions.ResourceOf(form), baseUri);
            SharedAssetConnections.Lease lease = _connections.Acquire(driver, td);
            lock (_gate)
            {
                _leases.Add(lease);
            }

            AssetConnection connection;
            try
            {
                // The shared connect is not tied to this activation; only this waiter stops
                // waiting when canceled. Its reference is released in the background, so a
                // hung connect is disposed once it finishes without blocking the caller.
                connection = await lease.Connect.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                _ = ReleaseAsync(lease).AsTask();
                throw;
            }
            catch
            {
                await ReleaseAsync(lease).ConfigureAwait(false);
                throw;
            }

            try
            {
                object rawForm = Newtonsoft.Json.Linq.JToken.Parse(form.Addressing.Metadata[DriverWotBinder.FormMetadataKey]);
                // Only property channels read and write a tag. Actions and events need none,
                // and event-only drivers (such as OPC A&E) refuse to create one.
                AssetTag tag = form.AffordanceKind == WotAffordanceKind.Property
                    ? driver.CreateTag(td, rawForm, td.Name, connection.UnitId, form.AffordanceName, null, null)
                    : null;

                return new DriverWotBindingChannel(form, connection.Asset, tag, td.Name, _isAssetAccessBlocked, () => ReleaseAsync(lease), _thingDescriptions.DataTypeOf(form));
            }
            catch
            {
                await ReleaseAsync(lease).ConfigureAwait(false);
                throw;
            }
        }

        /// <summary>
        /// Drops a channel's lease. When it was the last lease on the connection, the asset
        /// is disposed.
        /// </summary>
        private async ValueTask ReleaseAsync(SharedAssetConnections.Lease lease)
        {
            lock (_gate)
            {
                _leases.Remove(lease);
            }

            await lease.ReleaseAsync(DisposeAssetAsync).ConfigureAwait(false);
        }

        private static async ValueTask DisposeAssetAsync(IAsset asset)
        {
            WotAssetReconnector.Forget(asset);

            try
            {
                await asset.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log.Logger.Warning(ex, "Failed to dispose asset connection.");
            }
        }

        public async ValueTask DisposeAsync()
        {
            List<SharedAssetConnections.Lease> leases;
            lock (_gate)
            {
                leases = new List<SharedAssetConnections.Lease>(_leases);
                _leases.Clear();
            }

            foreach (SharedAssetConnections.Lease lease in leases)
            {
                await lease.ReleaseAsync(DisposeAssetAsync).ConfigureAwait(false);
            }
        }
    }
}
