namespace Opc.Ua.Edge.Translator.Tests.PubSub
{
    using System;
    using System.Collections.Concurrent;
    using System.Globalization;
    using System.IO;
    using System.Linq;
    using System.Net;
    using System.Net.Sockets;
    using System.Text;
    using System.Threading;
    using System.Threading.Tasks;

    /// <summary>The part of a NATS server a client needs to publish and subscribe.</summary>
    internal sealed class FakeNatsServer : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _stopping = new();
        private readonly ConcurrentDictionary<int, Connection> _connections = new();
        private readonly Task _accepting;
        private int _nextClientId;

        public FakeNatsServer(int port = 0)
        {
            _listener = new TcpListener(IPAddress.Loopback, port);
            _listener.Start();
            _accepting = AcceptAsync();
        }

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        public ConcurrentQueue<(string Subject, string Headers, byte[] Payload)> Published { get; } = new();

        /// <summary>The options the client connected with.</summary>
        public string ConnectOptions { get; private set; }

        /// <summary>Sent instead of accepting a client, if set.</summary>
        public string Refusal { get; set; }

        /// <summary>Whether to go away as soon as a client is connected.</summary>
        public bool StopsOnceConnected { get; set; }

        public bool HasSubscription(string subject) => _connections.Values.Any(c => c.Subscriptions.ContainsKey(subject));

        public async Task SendAsync(string subject, string payload, string replyTo = null)
        {
            foreach (Connection connection in _connections.Values)
            {
                if (connection.Subscriptions.TryGetValue(subject, out string sid))
                {
                    await connection.WriteAsync($"MSG {subject} {sid} {(replyTo == null ? string.Empty : replyTo + " ")}{Encoding.UTF8.GetByteCount(payload)}\r\n{payload}\r\n");
                }
            }
        }

        public Task ReportErrorAsync(string error) => Task.WhenAll(_connections.Values.Select(c => c.WriteAsync($"-ERR '{error}'\r\n")));

        public async ValueTask DisposeAsync()
        {
            await _stopping.CancelAsync();
            _listener.Stop();
            foreach (Connection connection in _connections.Values)
            {
                connection.Client.Dispose();
            }

            await _accepting;
            _stopping.Dispose();
        }

        private async Task AcceptAsync()
        {
            while (!_stopping.IsCancellationRequested)
            {
                try
                {
                    _ = ServeAsync(await _listener.AcceptTcpClientAsync(_stopping.Token), Interlocked.Increment(ref _nextClientId));
                }
                catch (Exception ex) when (ex is OperationCanceledException or SocketException or InvalidOperationException)
                {
                    // the listener is disposed, or stopped before the next client is accepted
                    return;
                }
            }
        }

        private async Task ServeAsync(TcpClient client, int id)
        {
            using var connection = new Connection(client);
            try
            {
                await connection.WriteAsync($$"""INFO {"server_id":"fake","server_name":"fake","version":"2.10.0","proto":1,"headers":true,"max_payload":1048576,"client_id":{{id}}}""" + "\r\n");
                _connections[id] = connection;
                while (await connection.ReadLineAsync() is string line)
                {
                    string[] words = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    switch (words.FirstOrDefault()?.ToUpperInvariant())
                    {
                        case "CONNECT":
                            ConnectOptions = line["CONNECT ".Length..];
                            if (Refusal != null)
                            {
                                await connection.WriteAsync($"-ERR '{Refusal}'\r\n");
                                return;
                            }

                            break;

                        case "PING":
                            if (StopsOnceConnected)
                            {
                                _listener.Stop();
                                await connection.WriteAsync("PONG\r\n");
                                return;
                            }

                            await connection.WriteAsync("PONG\r\n");
                            break;

                        case "SUB":
                            connection.Subscriptions[words[1]] = words[^1];
                            break;

                        case "PUB":
                            Published.Enqueue((words[1], string.Empty, await connection.ReadBytesAsync(int.Parse(words[^1], CultureInfo.InvariantCulture))));
                            break;

                        case "HPUB":
                            byte[] all = await connection.ReadBytesAsync(int.Parse(words[^1], CultureInfo.InvariantCulture));
                            int headers = int.Parse(words[^2], CultureInfo.InvariantCulture);
                            Published.Enqueue((words[1], Encoding.ASCII.GetString(all, 0, headers), all[headers..]));
                            break;
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
            {
                // The connection ended.
            }
            finally
            {
                _connections.TryRemove(id, out _);
            }
        }

        private sealed class Connection : IDisposable
        {
            private readonly SemaphoreSlim _writing = new(1, 1);
            private readonly BufferedStream _input;
            private readonly NetworkStream _stream;

            public Connection(TcpClient client)
            {
                Client = client;
                _stream = client.GetStream();
                _input = new BufferedStream(_stream);
            }

            public TcpClient Client { get; }

            public ConcurrentDictionary<string, string> Subscriptions { get; } = new();

            public async Task WriteAsync(string text)
            {
                await _writing.WaitAsync();
                try
                {
                    await _stream.WriteAsync(Encoding.UTF8.GetBytes(text));
                }
                finally
                {
                    _writing.Release();
                }
            }

            public async Task<string> ReadLineAsync()
            {
                var line = new StringBuilder();
                byte[] one = new byte[1];
                while (await _input.ReadAsync(one) == 1)
                {
                    if (one[0] == '\n')
                    {
                        return line.ToString().TrimEnd('\r');
                    }

                    line.Append((char)one[0]);
                }

                return null;
            }

            public async Task<byte[]> ReadBytesAsync(int count)
            {
                byte[] payload = new byte[count + 2];
                await _input.ReadExactlyAsync(payload);
                return payload[..count];
            }

            public void Dispose()
            {
                Client.Dispose();
                _writing.Dispose();
            }
        }
    }
}
