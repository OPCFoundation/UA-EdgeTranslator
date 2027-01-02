namespace Opc.Ua.Edge.Translator
{
    using System;
    using System.Net.WebSockets;
    using System.Threading;
    using System.Threading.Tasks;

    /// <summary>Limits the number of WebSocket connections devices have open to a protocol driver at the same time.</summary>
    public sealed class DeviceConnectionLimit(string variable)
    {
        public const int DefaultMaxConnections = 100;

        private static readonly TimeSpan _replaceTimeout = TimeSpan.FromSeconds(5);

        private readonly SemaphoreSlim _free = new(GetMaxConnections(variable));

        /// <summary>The limit in an environment variable, or the default if it is not a positive number.</summary>
        public static int GetMaxConnections(string variable) => DeviceWebSocket.GetLimit(variable, DefaultMaxConnections);

        /// <summary>
        /// Takes a place for a new connection, to be given back with <see cref="Leave"/>. If there is none
        /// left, a device that is still connected gets the place of its previous connection. Otherwise it
        /// could not connect again after a network failure, until the lost connection is noticed.
        /// </summary>
        /// <param name="previous">The connection that the new one replaces, or <c>null</c>.</param>
        /// <returns>Whether the device may connect.</returns>
        public async Task<bool> TryEnterAsync(WebSocket previous)
        {
            if (_free.Wait(0))
            {
                return true;
            }

            if (previous?.State is not (WebSocketState.Open or WebSocketState.CloseSent or WebSocketState.CloseReceived))
            {
                return false;
            }

            previous.Abort();
            return await _free.WaitAsync(_replaceTimeout).ConfigureAwait(false);
        }

        public void Leave() => _free.Release();
    }
}
