namespace Opc.Ua.Edge.Translator.Tests
{
    using System;
    using System.Collections.Concurrent;
    using System.Linq;
    using System.Net;
    using System.Net.Http;
    using System.Text;
    using System.Threading;
    using System.Threading.Tasks;

    /// <summary>
    /// A fake PI Web API for <see cref="ProtocolDrivers.PIAsset"/>: it records every request and answers
    /// with the response of a callback. The HEAD request of ConnectAsync on the base URL is answered
    /// with 200 unless <see cref="AnswerConnect"/> is false.
    /// </summary>
    internal sealed class PIFakeHandler : HttpMessageHandler
    {
        private readonly Func<Received, (HttpStatusCode Status, string Body)> _respond;

        public PIFakeHandler(Func<Received, (HttpStatusCode Status, string Body)> respond)
        {
            _respond = respond;
        }

        /// <summary>A received request; <see cref="Path"/> is below /piwebapi/ and <see cref="Query"/> is unescaped.</summary>
        public sealed record Received(HttpMethod Method, string Path, string Query, string Body, string Authorization);

        public bool AnswerConnect { get; set; } = true;

        public ConcurrentQueue<Received> Requests { get; } = new();

        /// <summary>The requests after the connect, which is a HEAD (and maybe a GET) on the base URL.</summary>
        public Received[] DataRequests => Requests.Where(r => r.Path.Length > 0).ToArray();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string body = request.Content == null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            string path = request.RequestUri.AbsolutePath;
            path = path.StartsWith("/piwebapi", StringComparison.Ordinal) ? path["/piwebapi".Length..] : path;
            var received = new Received(
                request.Method,
                Uri.UnescapeDataString(path.TrimStart('/')),
                Uri.UnescapeDataString(request.RequestUri.Query.TrimStart('?')),
                body,
                request.Headers.Authorization?.ToString());
            Requests.Enqueue(received);

            (HttpStatusCode status, string content) = AnswerConnect && request.Method == HttpMethod.Head && received.Path.Length == 0
                ? (HttpStatusCode.OK, null)
                : _respond(received);
            return new HttpResponseMessage(status)
            {
                Content = new StringContent(content ?? string.Empty, Encoding.UTF8, "application/json"),
                RequestMessage = request
            };
        }
    }
}
