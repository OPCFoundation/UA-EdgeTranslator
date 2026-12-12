namespace Opc.Ua.Edge.Translator.Tests
{
    using System;
    using System.Collections.Concurrent;
    using System.IO;
    using System.Linq;
    using System.Net;
    using System.Net.Sockets;
    using System.Text;
    using System.Threading.Tasks;

    /// <summary>
    /// An in-process HTTP server on a free loopback port that records every request
    /// (method, path, body and headers) and answers with configured responses. Requests
    /// without a configured response are answered with 404.
    /// </summary>
    internal sealed class RecordingHttpServer : IDisposable
    {
        private readonly HttpListener _listener;
        private readonly Task _loop;
        private readonly ConcurrentDictionary<string, (int Status, string Body)> _routes = new(StringComparer.Ordinal);

        public RecordingHttpServer()
        {
            for (int attempt = 0; ; attempt++)
            {
                Port = GetFreeTcpPort();
                BaseUrl = $"http://127.0.0.1:{Port}";
                _listener = new HttpListener();
                _listener.Prefixes.Add(BaseUrl + "/");

                try
                {
                    _listener.Start();
                    break;
                }
                catch (HttpListenerException) when (attempt < 5)
                {
                    // another process took the port between probing and binding
                    _listener.Close();
                }
            }

            _loop = Task.Run(ServeAsync);
        }

        public sealed record Request(string Method, string Path, string Body, string Authorization, string Accept, string ContentType);

        public int Port { get; private set; }

        /// <summary>The server's base URL without a trailing slash, e.g. <c>http://127.0.0.1:1234</c>.</summary>
        public string BaseUrl { get; private set; }

        public ConcurrentQueue<Request> Requests { get; } = new();

        public Request[] RequestsFor(string method) => Requests.Where(r => r.Method == method).ToArray();

        /// <summary>Answers <paramref name="method"/> requests for <paramref name="path"/> with the given status and body.</summary>
        public RecordingHttpServer Respond(string method, string path, int status, string body)
        {
            _routes[method + " " + path] = (status, body);
            return this;
        }

        public RecordingHttpServer Respond(string method, string path, string body) => Respond(method, path, 200, body);

        public static int GetFreeTcpPort()
        {
            TcpListener listener = new(IPAddress.Loopback, 0);
            listener.Start();
            try
            {
                return ((IPEndPoint)listener.LocalEndpoint).Port;
            }
            finally
            {
                listener.Stop();
            }
        }

        public void Dispose()
        {
            try { _listener.Stop(); } catch (ObjectDisposedException) { }
            try { _listener.Close(); } catch (ObjectDisposedException) { }
            try { _loop.Wait(TimeSpan.FromSeconds(2)); } catch (AggregateException) { }
        }

        private async Task ServeAsync()
        {
            while (_listener.IsListening)
            {
                HttpListenerContext context;
                try
                {
                    context = await _listener.GetContextAsync().ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException or InvalidOperationException)
                {
                    return;
                }

                try
                {
                    Handle(context);
                }
                catch (Exception ex) when (ex is HttpListenerException or IOException or ObjectDisposedException)
                {
                    // the client went away
                }
            }
        }

        private void Handle(HttpListenerContext context)
        {
            HttpListenerRequest request = context.Request;
            string body;
            using (StreamReader reader = new(request.InputStream, Encoding.UTF8))
            {
                body = reader.ReadToEnd();
            }

            string path = request.Url?.AbsolutePath ?? string.Empty;
            Requests.Enqueue(new Request(request.HttpMethod, path, body, request.Headers["Authorization"], request.Headers["Accept"], request.ContentType));

            (int status, string responseBody) = _routes.TryGetValue(request.HttpMethod + " " + path, out (int, string) route) ? route : (404, string.Empty);

            HttpListenerResponse response = context.Response;
            response.StatusCode = status;
            if (request.HttpMethod == "HEAD")
            {
                response.Close();
                return;
            }

            byte[] bytes = Encoding.UTF8.GetBytes(responseBody ?? string.Empty);
            response.ContentType = "application/json";
            response.ContentLength64 = bytes.Length;
            response.OutputStream.Write(bytes, 0, bytes.Length);
            response.OutputStream.Close();
        }
    }
}
