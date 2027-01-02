namespace Opc.Ua.Edge.Translator
{
    using System;
    using System.Collections.Generic;
    using System.Net.WebSockets;
    using System.Threading;
    using System.Threading.Tasks;

    /// <summary>Limits the number of WebSocket connections devices have open to a protocol driver at the same time.</summary>
    public sealed class DeviceConnectionLimit(string variable)
    {
        public const int DefaultMaxConnections = 100;

        private static readonly TimeSpan _replaceTimeout = TimeSpan.FromSeconds(5);

        private static readonly TimeSpan _abortInterval = TimeSpan.FromMilliseconds(100);

        private readonly SemaphoreSlim _free = new(GetMaxConnections(variable));

        // The number of places each device has or waits for.
        private readonly Dictionary<string, int> _devices = [];

        /// <summary>The limit in an environment variable, or the default if it is not a positive number.</summary>
        public static int GetMaxConnections(string variable) => DeviceWebSocket.GetLimit(variable, DefaultMaxConnections);

        /// <summary>
        /// Takes a place for a new connection, to be given back with <see cref="Leave"/>. If there is none
        /// left, a device that still has one gets the place of its previous connection. Otherwise it could
        /// not connect again after a network failure, until the lost connection is noticed and ended.
        /// </summary>
        /// <param name="device">The name of the device.</param>
        /// <param name="getPrevious">Gets the connection that the new one replaces, or <c>null</c> if it is not known (any more).</param>
        /// <returns>Whether the device may connect.</returns>
        public async Task<bool> TryEnterAsync(string device, Func<WebSocket> getPrevious)
        {
            Task<bool> entered;
            lock (_devices)
            {
                bool free = _free.Wait(0);
                int places = _devices.GetValueOrDefault(device);
                if (!free && (places == 0))
                {
                    return false;
                }

                _devices[device] = places + 1;
                if (free)
                {
                    return true;
                }

                entered = _free.WaitAsync(_replaceTimeout);
            }

            // The previous connection may only just be starting, so it is looked up until it has ended.
            do
            {
                getPrevious()?.Abort();
            }
            while (await Task.WhenAny(entered, Task.Delay(_abortInterval)).ConfigureAwait(false) != entered);

            if (await entered.ConfigureAwait(false))
            {
                return true;
            }

            lock (_devices)
            {
                Remove(device);
            }

            return false;
        }

        /// <summary>Gives back a place taken with <see cref="TryEnterAsync"/>.</summary>
        public void Leave(string device)
        {
            lock (_devices)
            {
                Remove(device);
                _free.Release();
            }
        }

        private void Remove(string device)
        {
            if (--_devices[device] == 0)
            {
                _devices.Remove(device);
            }
        }
    }
}
