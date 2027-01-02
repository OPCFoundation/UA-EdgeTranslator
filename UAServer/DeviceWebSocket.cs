namespace Opc.Ua.Edge.Translator
{
    using Serilog;
    using System;
    using System.Globalization;
    using System.Net.WebSockets;
    using System.Runtime.CompilerServices;
    using System.Text;
    using System.Threading;
    using System.Threading.Tasks;

    /// <summary>How <see cref="DeviceWebSocket.ReceiveAsync"/> ended.</summary>
    public enum DeviceMessageStatus
    {
        Received,
        Closed,
        TooLarge
    }

    /// <summary>A message received from a device; <paramref name="Text"/> is only set if it was received completely.</summary>
    public readonly record struct DeviceMessage(DeviceMessageStatus Status, string Text = null);

    /// <summary>
    /// The WebSocket connections devices open to a protocol driver. A message can have any number of
    /// fragments and no announced length, so its size is limited while it is received. Otherwise a
    /// single device could use up the memory of the whole translator.
    /// </summary>
    public static class DeviceWebSocket
    {
        private const int InitialBufferSize = 1024;

        private static readonly TimeSpan _closeTimeout = TimeSpan.FromSeconds(5);

        // A WebSocket allows only one send at a time.
        private static readonly ConditionalWeakTable<WebSocket, SemaphoreSlim> _sendLocks = [];

        /// <summary>The time a device has to take a message before it is disconnected.</summary>
        internal static TimeSpan SendTimeout { get; set; } = TimeSpan.FromSeconds(10);

        /// <summary>The limit in an environment variable, or the default if it is not a positive number.</summary>
        public static int GetLimit(string variable, int defaultValue)
        {
            string value = Environment.GetEnvironmentVariable(variable);
            if (string.IsNullOrWhiteSpace(value))
            {
                return defaultValue;
            }

            if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int limit) && (limit > 0))
            {
                return limit;
            }

            Log.Logger.Warning("{Variable} must be a positive number, using {Default} instead.", variable, defaultValue);
            return defaultValue;
        }

        /// <summary>Receives one message and stops as soon as it exceeds <paramref name="maxBytes"/>.</summary>
        public static async Task<DeviceMessage> ReceiveAsync(WebSocket webSocket, int maxBytes, CancellationToken cancellationToken)
        {
            // One more byte than allowed tells a message that is too large from one that just fits.
            int maxLength = Math.Min(maxBytes, Array.MaxLength - 1) + 1;
            byte[] buffer = new byte[Math.Min(InitialBufferSize, maxLength)];
            int length = 0;

            while (true)
            {
                WebSocketReceiveResult result = await webSocket.ReceiveAsync(new ArraySegment<byte>(buffer, length, buffer.Length - length), cancellationToken).ConfigureAwait(false);
                if (result.CloseStatus.HasValue)
                {
                    return new DeviceMessage(DeviceMessageStatus.Closed);
                }

                length += result.Count;
                if (length == maxLength)
                {
                    return new DeviceMessage(DeviceMessageStatus.TooLarge);
                }

                if (result.EndOfMessage)
                {
                    return new DeviceMessage(DeviceMessageStatus.Received, Encoding.UTF8.GetString(buffer, 0, length));
                }

                if (length == buffer.Length)
                {
                    Array.Resize(ref buffer, (int)Math.Min(2L * buffer.Length, maxLength));
                }
            }
        }

        /// <summary>
        /// Sends a message. A device that does not read its messages is disconnected, as it would
        /// block the sender forever. Await this before reading the next message of the device, so that
        /// unsent answers cannot add up.
        /// </summary>
        /// <exception cref="TimeoutException">The device did not take the message in time.</exception>
        public static async Task SendAsync(WebSocket webSocket, string text)
        {
            SemaphoreSlim sendLock = _sendLocks.GetValue(webSocket, _ => new SemaphoreSlim(1, 1));
            using CancellationTokenSource timeout = new(SendTimeout);
            try
            {
                await sendLock.WaitAsync(timeout.Token).ConfigureAwait(false);
                try
                {
                    await webSocket.SendAsync(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, true, timeout.Token).ConfigureAwait(false);
                }
                finally
                {
                    sendLock.Release();
                }
            }
            catch (OperationCanceledException ex)
            {
                webSocket.Abort();
                throw new TimeoutException("The device does not read its messages and was disconnected.", ex);
            }
        }

        /// <summary>
        /// Closes the connection of a device that sent a message that is too large. What it still sends
        /// is discarded for a moment, as it might not get the reason otherwise.
        /// </summary>
        public static async Task CloseTooLargeAsync(WebSocket webSocket, int maxBytes)
        {
            using CancellationTokenSource timeout = new(_closeTimeout);
            try
            {
                await webSocket.CloseAsync(
                    WebSocketCloseStatus.MessageTooBig,
                    string.Create(CultureInfo.InvariantCulture, $"Message exceeds {maxBytes} bytes"),
                    timeout.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or ObjectDisposedException)
            {
                Log.Logger.Debug(ex, "The device did not complete the close handshake.");
                webSocket.Abort();
            }
        }

        /// <summary>
        /// Closes a connection that a device replaced with a new one. It is not read any further, so that
        /// unfinished messages on replaced connections cannot add up.
        /// </summary>
        public static async Task CloseReplacedAsync(WebSocket webSocket)
        {
            using CancellationTokenSource timeout = new(_closeTimeout);
            try
            {
                await webSocket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "Client sent new websocket request", timeout.Token).ConfigureAwait(false);
            }
            finally
            {
                webSocket.Abort();
            }
        }
    }
}
