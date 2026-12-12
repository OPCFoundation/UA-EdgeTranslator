namespace Opc.Ua.Edge.Translator.ProtocolDrivers
{
    using Newtonsoft.Json.Linq;
    using Opc.Ua.Edge.Translator.Interfaces;
    using Opc.Ua.Edge.Translator.Models;
    using Serilog;
    using System;
    using System.Collections.Generic;
    using System.Net.Http;
    using System.Net.Http.Headers;
    using System.Text;
    using System.Threading;
    using System.Threading.Tasks;

    /// <summary>
    /// Runtime asset for DMTF Redfish managed devices (servers, BMCs, chassis).
    /// Implements <see cref="IAsset"/> by issuing standard Redfish REST calls:
    /// GET for property reads (with optional JSON Pointer extraction), PATCH
    /// for property writes, and POST for Redfish Actions.
    /// </summary>
    public class RedfishAsset : IAsset
    {
        private string _baseUrl = string.Empty;
        private readonly HttpClient _client = new();

        public bool IsConnected { get; private set; } = false;

        public async Task ConnectAsync(string ipAddress, int port, CancellationToken cancellationToken = default)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(ipAddress))
                {
                    throw new ArgumentException("Redfish endpoint host is empty.", nameof(ipAddress));
                }

                // If the caller passed a full URL keep it; otherwise default to https.
                if (ipAddress.Contains("://", StringComparison.Ordinal))
                {
                    _baseUrl = ipAddress.TrimEnd('/');
                }
                else if (port > 0)
                {
                    _baseUrl = $"https://{ipAddress}:{port}";
                }
                else
                {
                    _baseUrl = $"https://{ipAddress}";
                }

                ApplyAuthFromEnvironment(_client);

                // Verify connectivity by reading the Redfish service root.
                using HttpRequestMessage request = new HttpRequestMessage(HttpMethod.Get, _baseUrl + "/redfish/v1/");
                using HttpResponseMessage response = await _client.SendAsync(request, cancellationToken).ConfigureAwait(false);
                response.EnsureSuccessStatusCode();

                IsConnected = true;
                Log.Logger.Information("Connected to Redfish service at " + _baseUrl);
            }
            catch (Exception ex)
            {
                IsConnected = false;
                Log.Logger.Error(ex.Message, ex);
            }
        }

        public Task DisconnectAsync(CancellationToken cancellationToken = default)
        {
            IsConnected = false;
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            IsConnected = false;
            _client.Dispose();
            return ValueTask.CompletedTask;
        }

        public string GetRemoteEndpoint()
        {
            return _baseUrl;
        }

        public async Task<object> ReadAsync(AssetTag tag, CancellationToken cancellationToken = default)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(tag?.Address))
                {
                    return null;
                }

                // Split <resourcePath>#<jsonPointer>.
                SplitAddress(tag.Address, out string resourcePath, out string jsonPointer);

                string url = _baseUrl.TrimEnd('/') + "/" + resourcePath.TrimStart('/');

                using HttpRequestMessage request = new HttpRequestMessage(HttpMethod.Get, url);
                using HttpResponseMessage response = await _client.SendAsync(request, cancellationToken).ConfigureAwait(false);
                response.EnsureSuccessStatusCode();

                string content = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

                JToken token;
                try
                {
                    JObject json = JObject.Parse(content);
                    token = string.IsNullOrEmpty(jsonPointer)
                        ? json
                        : ResolveJsonPointer(json, jsonPointer);
                }
                catch (Exception)
                {
                    return ConvertTyped(content, tag.Type);
                }

                if (token == null)
                {
                    return null;
                }

                return ConvertTyped(token.Type == JTokenType.String ? token.ToString() : token.ToString(Newtonsoft.Json.Formatting.None), tag.Type);
            }
            catch (Exception ex)
            {
                Log.Logger.Error(ex.Message, ex);
                return null;
            }
        }

        public async Task WriteAsync(AssetTag tag, object value, CancellationToken cancellationToken = default)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(tag?.Address) || value == null)
                {
                    return;
                }

                SplitAddress(tag.Address, out string resourcePath, out string jsonPointer);
                if (string.IsNullOrEmpty(jsonPointer))
                {
                    throw new InvalidOperationException(
                        "Redfish writes require a JSON Pointer fragment in the form address (e.g. '/redfish/v1/Systems/1#/IndicatorLED').");
                }

                string url = _baseUrl.TrimEnd('/') + "/" + resourcePath.TrimStart('/');

                // Build the smallest patch document covering only the addressed field.
                JObject patch = BuildPatchDocument(jsonPointer, value, tag.Type);

                using StringContent content = new StringContent(patch.ToString(Newtonsoft.Json.Formatting.None), Encoding.UTF8, "application/json");
                using HttpRequestMessage request = new HttpRequestMessage(new HttpMethod("PATCH"), url) { Content = content };
                using HttpResponseMessage response = await _client.SendAsync(request, cancellationToken).ConfigureAwait(false);
                response.EnsureSuccessStatusCode();
            }
            catch (Exception ex)
            {
                Log.Logger.Error(ex.Message, ex);
            }
        }

        public async Task<AssetActionResult> ExecuteActionAsync(MethodState method, IList<object> inputArgs, CancellationToken cancellationToken = default)
        {
            try
            {
                // The action's address is taken from the method's BrowseName fall-back, or
                // for Redfish from a dedicated form already mapped onto the OPC UA method
                // by AddNodeForWoTForm (Href is passed through tag.Address elsewhere).
                string actionName = method.BrowseName.Name;
                string url = _baseUrl.TrimEnd('/') + "/" + actionName.TrimStart('/');

                string body;
                if (inputArgs != null && inputArgs.Count > 0 && inputArgs[0] != null)
                {
                    string raw = inputArgs[0].ToString();
                    // Pass through JSON bodies as-is, otherwise wrap as { "Action": "..." }
                    body = LooksLikeJson(raw) ? raw : "{\"ResetType\":\"" + raw.Replace("\"", "\\\"") + "\"}";
                }
                else
                {
                    body = "{}";
                }

                using StringContent content = new StringContent(body, Encoding.UTF8, "application/json");
                using HttpRequestMessage request = new HttpRequestMessage(HttpMethod.Post, url) { Content = content };
                using HttpResponseMessage response = await _client.SendAsync(request, cancellationToken).ConfigureAwait(false);
                response.EnsureSuccessStatusCode();

                string result = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

                // The response body is the action's output, not a status word.
                return AssetActionResult.Success(result, new List<object> { result });
            }
            catch (Exception ex)
            {
                Log.Logger.Error(ex.Message, ex);
                return AssetActionResult.FromStatus(null);
            }
        }

        // -----------------------------------------------------------------
        // Helpers
        // -----------------------------------------------------------------

        /// <summary>
        /// Read REDFISH_USERNAME / REDFISH_PASSWORD from the environment and
        /// apply HTTP Basic auth. Redfish also supports session-based auth
        /// (POST /redfish/v1/SessionService/Sessions returning X-Auth-Token);
        /// Basic auth is sufficient for the typical edge-translator deployment
        /// where credentials are managed via a Kubernetes Secret.
        /// </summary>
        public void ApplyAuthFromEnvironment(HttpClient client)
        {
            client.DefaultRequestHeaders.Authorization = null;
            client.DefaultRequestHeaders.Accept.Clear();
            client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

            var user = Environment.GetEnvironmentVariable("REDFISH_USERNAME");
            var pass = Environment.GetEnvironmentVariable("REDFISH_PASSWORD");
            if (!string.IsNullOrWhiteSpace(user) && pass != null)
            {
                var token = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{user}:{pass}"));
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", token);
            }
        }

        private static void SplitAddress(string address, out string resourcePath, out string jsonPointer)
        {
            int hash = address.IndexOf('#');
            if (hash < 0)
            {
                resourcePath = address;
                jsonPointer = string.Empty;
                return;
            }

            resourcePath = address.Substring(0, hash);
            jsonPointer = address.Substring(hash + 1);
        }

        /// <summary>
        /// Resolve an RFC 6901 JSON Pointer (e.g. "/Status/Health" or
        /// "/Members/0/@odata.id") segment by segment. Unlike a JSON Path, this
        /// keeps Redfish property names containing '.' or '@' intact.
        /// </summary>
        private static JToken ResolveJsonPointer(JToken root, string pointer)
        {
            JToken current = root;
            foreach (string rawSegment in pointer.TrimStart('/').Split('/'))
            {
                // unescape JSON Pointer: ~1 -> '/', then ~0 -> '~'
                string segment = rawSegment.Replace("~1", "/").Replace("~0", "~");
                current = current switch
                {
                    JObject obj => obj[segment],
                    JArray array when int.TryParse(segment, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int index) && (index < array.Count) => array[index],
                    _ => null
                };

                if (current == null)
                {
                    return null;
                }
            }

            return current;
        }

        private static JObject BuildPatchDocument(string jsonPointer, object value, string type)
        {
            // Walk the JSON pointer, building nested objects so we end up with
            // { "Parent": { "Child": <value> } } for "/Parent/Child".
            string[] segments = jsonPointer.TrimStart('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length == 0)
            {
                throw new InvalidOperationException("Cannot PATCH the resource root; specify a JSON Pointer in the address.");
            }

            JToken leaf = JToken.FromObject(CoerceValue(value, type));
            for (int i = segments.Length - 1; i >= 0; i--)
            {
                var wrapper = new JObject
                {
                    [segments[i].Replace("~1", "/").Replace("~0", "~")] = leaf
                };
                leaf = wrapper;
            }

            return (JObject)leaf;
        }

        private static object CoerceValue(object value, string type)
        {
            string s = value?.ToString();
            return type switch
            {
                "Float" => float.Parse(s, System.Globalization.CultureInfo.InvariantCulture),
                "Double" => double.Parse(s, System.Globalization.CultureInfo.InvariantCulture),
                "Integer" => int.Parse(s, System.Globalization.CultureInfo.InvariantCulture),
                "Long" => long.Parse(s, System.Globalization.CultureInfo.InvariantCulture),
                "Boolean" => bool.Parse(s),
                _ => s
            };
        }

        private static object ConvertTyped(string content, string type)
        {
            content = (content ?? string.Empty).Trim().Trim('"');

            if (string.IsNullOrEmpty(content))
            {
                return null;
            }

            return type switch
            {
                "Float" => float.Parse(content, System.Globalization.CultureInfo.InvariantCulture),
                "Double" => double.Parse(content, System.Globalization.CultureInfo.InvariantCulture),
                "Integer" => int.Parse(content, System.Globalization.CultureInfo.InvariantCulture),
                "Long" => long.Parse(content, System.Globalization.CultureInfo.InvariantCulture),
                "Boolean" => bool.Parse(content),
                _ => content
            };
        }

        private static bool LooksLikeJson(string content)
        {
            if (string.IsNullOrWhiteSpace(content))
            {
                return false;
            }

            content = content.Trim();
            return (content.StartsWith("{") && content.EndsWith("}")) || (content.StartsWith("[") && content.EndsWith("]"));
        }
    }
}
