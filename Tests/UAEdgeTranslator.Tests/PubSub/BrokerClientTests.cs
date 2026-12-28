namespace Opc.Ua.Edge.Translator.Tests.PubSub
{
    using Confluent.Kafka;
    using MQTTnet;
    using MQTTnet.Protocol;
    using MQTTnet.Server;
    using Opc.Ua.Edge.Translator.PubSub;
    using System;
    using System.Collections.Concurrent;
    using System.Collections.Generic;
    using System.Linq;
    using System.Net;
    using System.Net.Security;
    using System.Net.Sockets;
    using System.Security.Cryptography;
    using System.Security.Cryptography.X509Certificates;
    using System.Text;
    using System.Threading.Tasks;
    using Xunit;
    using static PubSubTest;

    public sealed class BrokerClientTests
    {
        private static readonly Dictionary<string, string> s_cloudEvent = new()
        {
            ["type"] = "ua-metadata",
            ["source"] = "Straße 1",
            ["datacontenttype"] = "application/json"
        };

        private static int GetFreePort()
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            return ((IPEndPoint)listener.LocalEndpoint).Port;
        }

        private static X509Certificate2 CreateCertificate(string name = "CN=localhost", bool ecdsa = false)
        {
            using RSA rsa = RSA.Create(2048);
            using ECDsa ec = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            CertificateRequest request = ecdsa
                ? new CertificateRequest(name, ec, HashAlgorithmName.SHA256)
                : new CertificateRequest(name, rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            using X509Certificate2 certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
            return X509CertificateLoader.LoadPkcs12(certificate.Export(X509ContentType.Pkcs12), null, X509KeyStorageFlags.Exportable);
        }

        private static IBrokerClient Create(BrokerOptions options) =>
            BrokerClient.Create(options, "line1", "group", () => Task.FromResult(CreateCertificate("CN=client")));

        private static async Task WaitForConnectionAsync(IBrokerClient client)
        {
            try
            {
                await WaitForAsync(() => client.IsConnected, "the connection");
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException($"Not connected: {client.LastError}", ex);
            }
        }

        private static async Task<MqttServer> StartMqttAsync(int port, Action<MqttServerOptionsBuilder> configure = null)
        {
            MqttServerOptionsBuilder builder = new MqttServerOptionsBuilder().WithDefaultEndpoint().WithDefaultEndpointPort(port).WithDefaultEndpointBoundIPAddress(IPAddress.Loopback);
            configure?.Invoke(builder);
            MqttServer server = new MqttServerFactory().CreateMqttServer(builder.Build());
            await server.StartAsync();
            return server;
        }

        private static BrokerOptions Mqtt(int port) => new() { Protocol = BrokerProtocol.MQTT, Url = "127.0.0.1", ConfiguredPort = port, TlsEnabled = false };

        [Fact]
        public async Task Mqtt_messages_are_sent_and_received()
        {
            int port = GetFreePort();
            using MqttServer server = await StartMqttAsync(port);
            var published = new ConcurrentQueue<MqttApplicationMessage>();
            server.InterceptingPublishAsync += args =>
            {
                if (args.ApplicationMessage.Topic == "refused")
                {
                    args.Response.ReasonCode = MqttPubAckReasonCode.NotAuthorized;
                    args.ProcessPublish = false;
                }

                published.Enqueue(args.ApplicationMessage);
                return Task.CompletedTask;
            };
            var received = new ConcurrentQueue<ReceivedMessage>();
            await using IBrokerClient client = Create(Mqtt(port));
            await Assert.ThrowsAsync<BrokerNotConnectedException>(() => client.PublishAsync(new BrokerMessage("early", []), default));
            client.Subscribe("plant/+/commands", _ => throw new InvalidOperationException("must not end the connection"));
            client.Subscribe("plant/+/commands", received.Enqueue);
            client.Subscribe("other", received.Enqueue);
            client.Start();
            await WaitForConnectionAsync(client);
            Assert.Null(client.LastError);

            await client.PublishAsync(new BrokerMessage("data", "hello"u8.ToArray(), s_cloudEvent), default);
            await client.PublishAsync(new BrokerMessage("plant/1/commands", "command"u8.ToArray()), default);
            InvalidOperationException refused = await Assert.ThrowsAsync<InvalidOperationException>(() => client.PublishAsync(new BrokerMessage("refused", []), default));
            Assert.Contains("NotAuthorized", refused.Message, StringComparison.Ordinal);

            MqttApplicationMessage message = published.First();
            Assert.Equal("data", message.Topic);
            Assert.Equal(MqttQualityOfServiceLevel.AtLeastOnce, message.QualityOfServiceLevel);
            Assert.Equal("application/json", message.ContentType);
            Assert.Contains(message.UserProperties, p => p.Name == "source" && Encoding.UTF8.GetString(p.ValueBuffer.Span) == "Straße 1");
            await WaitForAsync(() => !received.IsEmpty, "the command");
            ReceivedMessage command = Assert.Single(received);
            Assert.Equal(("plant/1/commands", "command", null), (command.Topic, Encoding.UTF8.GetString(command.Payload), command.ReplyTo));

            await server.InjectApplicationMessage(new InjectedMqttApplicationMessage(
                new MqttApplicationMessageBuilder().WithTopic("other").WithResponseTopic("inbox").Build()) { SenderClientId = "test" });
            await WaitForAsync(() => received.Count == 2, "the second command");
            Assert.Equal("inbox", received.Last().ReplyTo);
        }

        [Fact]
        public async Task Mqtt_connects_again_after_the_connection_was_lost()
        {
            int port = GetFreePort();
            await using var client = new MqttBrokerClient(Mqtt(port), "line1", null) { RetryDelay = TimeSpan.FromMilliseconds(100) };
            client.Start();
            await WaitForAsync(() => client.LastError != null, "the first error");
            Assert.False(client.IsConnected);

            using (MqttServer server = await StartMqttAsync(port))
            {
                await WaitForConnectionAsync(client);
                await server.StopAsync();
                await WaitForAsync(() => !client.IsConnected, "the connection to end");
            }

            using MqttServer restarted = await StartMqttAsync(port);
            await WaitForConnectionAsync(client);
        }

        // Accepts MQTT 3.1.1 only and confirms what is published; returns the topics.
        private static async Task RunOldBrokerAsync(TcpListener listener, bool refusesPolitely, ConcurrentQueue<byte> versions, ConcurrentQueue<string> topics)
        {
            while (true)
            {
                using TcpClient connection = await listener.AcceptTcpClientAsync();
                NetworkStream stream = connection.GetStream();
                byte[] packet = await ReadPacketAsync(stream);
                byte version = packet[8];
                versions.Enqueue(version);
                if (version != 4)
                {
                    if (refusesPolitely)
                    {
                        await stream.WriteAsync(new byte[] { 0x20, 2, 0, 1 });
                    }

                    continue;
                }

                await stream.WriteAsync(new byte[] { 0x20, 2, 0, 0 });
                while ((packet = await ReadPacketAsync(stream)) != null)
                {
                    if (packet[0] >> 4 == 3)
                    {
                        int length = packet[3];
                        topics.Enqueue(Encoding.UTF8.GetString(packet, 4, length));
                        await stream.WriteAsync(new byte[] { 0x40, 2, packet[4 + length], packet[5 + length] });
                    }
                }
            }
        }

        // Only for packets shorter than 128 bytes.
        private static async Task<byte[]> ReadPacketAsync(NetworkStream stream)
        {
            var header = new byte[2];
            if (await stream.ReadAtLeastAsync(header, 2, throwOnEndOfStream: false) < 2)
            {
                return null;
            }

            var packet = new byte[2 + header[1]];
            header.CopyTo(packet, 0);
            await stream.ReadExactlyAsync(packet.AsMemory(2));
            return packet;
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task Mqtt_falls_back_to_version_3_1_1_for_brokers_without_version_5(bool refusesPolitely)
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var versions = new ConcurrentQueue<byte>();
            var topics = new ConcurrentQueue<string>();
            Task broker = RunOldBrokerAsync(listener, refusesPolitely, versions, topics);
            await using var client = new MqttBrokerClient(Mqtt(((IPEndPoint)listener.LocalEndpoint).Port), "line1", null) { RetryDelay = TimeSpan.FromMilliseconds(100) };
            client.Start();
            await WaitForConnectionAsync(client);

            await client.PublishAsync(new BrokerMessage("meta", "hello"u8.ToArray(), s_cloudEvent), default);

            Assert.Equal("meta", Assert.Single(topics));
            Assert.Equal(new byte[] { 5, 4 }, versions);
            Assert.False(broker.IsCompleted);
        }

        [Fact]
        public async Task Mqtt_reports_why_the_broker_refuses_it()
        {
            int port = GetFreePort();
            using MqttServer server = await StartMqttAsync(port);
            string password = null;
            server.ValidatingConnectionAsync += args =>
            {
                password = args.Password;
                args.ReasonCode = args.Password == "secret" ? MqttConnectReasonCode.Success : MqttConnectReasonCode.BadUserNameOrPassword;
                return Task.CompletedTask;
            };
            server.InterceptingSubscriptionAsync += args =>
            {
                args.Response.ReasonCode = MqttSubscribeReasonCode.NotAuthorized;
                args.ProcessSubscription = false;
                return Task.CompletedTask;
            };

            await using IBrokerClient wrong = Create(Mqtt(port) with { Username = "user", Password = "guess" });
            wrong.Start();
            await WaitForAsync(() => wrong.LastError != null, "the refusal");
            Assert.Contains("BadUserNameOrPassword", wrong.LastError, StringComparison.Ordinal);
            Assert.Equal("guess", password);

            await using IBrokerClient client = Create(Mqtt(port) with { Username = "user", Password = "secret" });
            client.Subscribe("commands", _ => { });
            client.Start();
            await WaitForAsync(() => client.LastError != null, "the refused subscription");
            Assert.Contains("refused the subscription to commands", client.LastError, StringComparison.Ordinal);
            Assert.False(client.IsConnected);
        }

        [Fact]
        public async Task Mqtt_can_use_tls_with_a_client_certificate()
        {
            int port = GetFreePort();
            string presented = null;
            using X509Certificate2 certificate = CreateCertificate();
            using MqttServer server = await StartMqttAsync(GetFreePort(), builder =>
            {
                builder.WithEncryptedEndpoint().WithEncryptedEndpointPort(port).WithEncryptedEndpointBoundIPAddress(IPAddress.Loopback).WithEncryptionCertificate(certificate);
                builder.WithClientCertificate((_, remote, _, _) =>
                {
                    presented = remote?.Subject;
                    return remote?.Subject == "CN=client";
                });
            });

            await using IBrokerClient strict = Create(Mqtt(port) with { TlsEnabled = true });
            strict.Start();
            await WaitForAsync(() => strict.LastError != null, "the untrusted certificate to be refused");
            Assert.False(strict.IsConnected);

            await using IBrokerClient client = Create(Mqtt(port) with { TlsEnabled = true, AllowUntrustedCertificate = true, UseClientCertificate = true });
            client.Start();
            await WaitForConnectionAsync(client);
            Assert.Equal("CN=client", presented);
        }

        [Fact]
        public async Task Mqtt_options_cover_web_sockets_and_azure_iot_hub()
        {
            var options = new BrokerOptions { Url = "wss://broker.local/mqtt", TlsEnabled = true };
            MqttClientOptions webSocket = await new MqttBrokerClient(options, "line1", null).CreateOptionsAsync();
            Assert.Equal("wss://broker.local/mqtt", Assert.IsType<MqttClientWebSocketOptions>(webSocket.ChannelOptions).Uri);

            string key = Convert.ToBase64String("key"u8);
            var hub = new BrokerOptions { Url = "hub.azure-devices.net", TlsEnabled = true, Username = "hub.azure-devices.net/line1", Password = key, CreateSasToken = true };
            MqttClientOptions sas = await new MqttBrokerClient(hub, "line1", null).CreateOptionsAsync();
            Assert.Equal(MQTTnet.Formatter.MqttProtocolVersion.V311, sas.ProtocolVersion);
            Assert.Equal(MQTTnet.Formatter.MqttProtocolVersion.V500, webSocket.ProtocolVersion);
            Assert.StartsWith("SharedAccessSignature sr=hub.azure-devices.net%2Fdevices%2Fline1&sig=", Encoding.UTF8.GetString(sas.Credentials.GetPassword(sas)), StringComparison.Ordinal);

            string token = MqttBrokerClient.CreateSasToken("hub", "device", key, DateTimeOffset.FromUnixTimeSeconds(1000));
            string signature = WebUtility.UrlEncode(Convert.ToBase64String(HMACSHA256.HashData("key"u8, "hub%2Fdevices%2Fdevice\n1000"u8)));
            Assert.Equal($"SharedAccessSignature sr=hub%2Fdevices%2Fdevice&sig={signature}&se=1000", token);
        }

        [Fact]
        public void Only_a_failed_revocation_check_is_tolerated()
        {
            using X509Certificate2 certificate = CreateCertificate();
            using var chain = new X509Chain();
            chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
            chain.Build(certificate);

            Assert.True(MqttBrokerClient.IsAcceptable(SslPolicyErrors.None, null));
            Assert.False(MqttBrokerClient.IsAcceptable(SslPolicyErrors.RemoteCertificateChainErrors, chain));
            Assert.False(MqttBrokerClient.IsAcceptable(SslPolicyErrors.RemoteCertificateNameMismatch, chain));
        }

        private static BrokerOptions Nats(int port) => new() { Protocol = BrokerProtocol.NATS, Url = "127.0.0.1", ConfiguredPort = port, TlsEnabled = false };

        [Fact]
        public async Task Nats_messages_are_sent_and_received()
        {
            await using var server = new FakeNatsServer();
            var received = new ConcurrentQueue<ReceivedMessage>();
            await using IBrokerClient client = Create(Nats(server.Port) with { Username = "user", Password = "secret" });
            await Assert.ThrowsAsync<BrokerNotConnectedException>(() => client.PublishAsync(new BrokerMessage("early", []), default));
            client.Subscribe("plant/commands", received.Enqueue);
            client.Start();
            await WaitForConnectionAsync(client);
            Assert.Contains("\"user\"", server.ConnectOptions, StringComparison.Ordinal);

            await client.PublishAsync(new BrokerMessage("plant/data", "hello"u8.ToArray(), s_cloudEvent), default);
            (string subject, string headers, byte[] payload) = Assert.Single(server.Published);
            Assert.Equal(("plant.data", "hello"), (subject, Encoding.UTF8.GetString(payload)));
            Assert.Contains("Content-Type: application/json", headers, StringComparison.Ordinal);
            Assert.Contains("ce-type: ua-metadata", headers, StringComparison.Ordinal);
            Assert.Contains("ce-source: Stra%C3%9Fe%201", headers, StringComparison.Ordinal);
            Assert.DoesNotContain("ce-datacontenttype", headers, StringComparison.Ordinal);

            await WaitForAsync(() => server.HasSubscription("plant.commands"), "the subscription");
            await server.SendAsync("plant.commands", "one", "_INBOX.1");
            await server.SendAsync("plant.commands", string.Empty);
            await WaitForAsync(() => received.Count == 2, "the commands");
            Assert.Equal(("one", "_INBOX.1"), (Encoding.UTF8.GetString(received.First().Payload), received.First().ReplyTo));
            Assert.Null(received.Last().ReplyTo);

            await server.ReportErrorAsync("Permissions Violation for Publish to \"plant.data\"");
            await WaitForAsync(() => client.LastError != null, "the error");
            Assert.Contains("Permissions Violation", client.LastError, StringComparison.Ordinal);
        }

        [Fact]
        public async Task Nats_connects_again_after_the_connection_was_lost()
        {
            var server = new FakeNatsServer();
            int port = server.Port;
            await using var client = new NatsBrokerClient(Nats(port), "line1", null) { RetryDelay = TimeSpan.FromMilliseconds(100) };
            client.Subscribe("commands", _ => { });
            client.Start();
            await WaitForConnectionAsync(client);
            await server.DisposeAsync();
            await WaitForAsync(() => !client.IsConnected, "the connection to end");
            await Assert.ThrowsAsync<BrokerNotConnectedException>(() => client.PublishAsync(new BrokerMessage("data", []), default));

            await using var restarted = new FakeNatsServer(port);
            await WaitForConnectionAsync(client);
            await WaitForAsync(() => restarted.HasSubscription("commands"), "the subscription");
            await client.PublishAsync(new BrokerMessage("data", "back"u8.ToArray()), default);
            Assert.Single(restarted.Published);
        }

        // The connection may be lost before the client has finished setting it up. It must not
        // be taken for connected then, which depends on timing, so this is tried repeatedly.
        [Fact]
        public async Task Nats_notices_a_connection_that_is_lost_right_away()
        {
            for (int i = 0; i < 50; i++)
            {
                await using var server = new FakeNatsServer { StopsOnceConnected = true };
                await using var client = new NatsBrokerClient(Nats(server.Port), "line1", null) { RetryDelay = TimeSpan.FromMinutes(1) };
                client.Subscribe("commands", _ => { });
                client.Start();
                await WaitForAsync(() => !client.IsConnected && client.LastError != null, $"the end of connection {i}", 5);
            }
        }

        [Fact]
        public async Task Nats_reports_why_the_server_refuses_it()
        {
            await using var server = new FakeNatsServer { Refusal = "Authorization Violation" };
            await using IBrokerClient client = Create(Nats(server.Port) with { Password = "token" });
            client.Start();

            await WaitForAsync(() => client.LastError != null, "the refusal");
            Assert.False(client.IsConnected);
            Assert.Contains("token", server.ConnectOptions, StringComparison.Ordinal);
        }

        [Fact]
        public async Task Nats_options_follow_the_settings()
        {
            var client = new NatsBrokerClient(
                new BrokerOptions { Protocol = BrokerProtocol.NATS, Url = "nats.local", TlsEnabled = true, AllowUntrustedCertificate = true, UseClientCertificate = true },
                "line1",
                () => Task.FromResult(CreateCertificate("CN=client")));
            NATS.Client.Core.NatsOpts options = await client.CreateOptionsAsync();

            Assert.Equal("nats://nats.local:4222", options.Url);
            Assert.Equal(NATS.Client.Core.TlsMode.Require, options.TlsOpts.Mode);
            Assert.True(options.TlsOpts.InsecureSkipVerify);
            var tls = new SslClientAuthenticationOptions();
            await options.TlsOpts.ConfigureClientAuthentication(tls);
            Assert.Equal("CN=client", tls.ClientCertificateContext.TargetCertificate.Subject);
        }

        [Theory]
        [InlineData("plant/line/data", "plant.line.data")]
        [InlineData("/plant/+/#", "plant.*.>")]
        [InlineData("plant.data", "plant.data")]
        public void Nats_subjects_can_be_written_as_topics(string topic, string subject)
        {
            Assert.Equal(subject, NatsBrokerClient.ToSubject(topic));
        }

        // librdkafka has a Kafka cluster built in for tests; it lives as long as the producer that created it.
        private static (IProducer<Null, byte[]> Cluster, BrokerOptions Options) StartKafka()
        {
            var config = new ProducerConfig { BootstrapServers = "ignored" };
            config.Set("test.mock.num.brokers", "1");
            IProducer<Null, byte[]> cluster = new ProducerBuilder<Null, byte[]>(config).SetLogHandler((_, _) => { }).Build();
            using IAdminClient admin = new DependentAdminClientBuilder(cluster.Handle).Build();
            BrokerMetadata broker = admin.GetMetadata(TimeSpan.FromSeconds(10)).Brokers.Single();
            return (cluster, new BrokerOptions { Protocol = BrokerProtocol.Kafka, Url = $"{broker.Host}:{broker.Port}", TlsEnabled = false });
        }

        [Fact]
        public async Task Kafka_messages_are_sent_and_received()
        {
            (IProducer<Null, byte[]> cluster, BrokerOptions options) = StartKafka();
            using (cluster)
            {
                var received = new ConcurrentQueue<ReceivedMessage>();
                await using (IBrokerClient client = Create(options))
                {
                    await Assert.ThrowsAsync<BrokerNotConnectedException>(() => client.PublishAsync(new BrokerMessage("early", []), default));
                    client.Subscribe("commands", received.Enqueue);
                    client.Start();
                    await WaitForConnectionAsync(client);

                    await client.PublishAsync(new BrokerMessage("commands", "hello"u8.ToArray(), s_cloudEvent), default);
                    await WaitForAsync(() => !received.IsEmpty, "the command");
                    Assert.True(client.IsConnected);
                    Assert.Null(client.LastError);
                }

                ReceivedMessage message = Assert.Single(received);
                Assert.Equal(("commands", "hello"), (message.Topic, Encoding.UTF8.GetString(message.Payload)));
                Assert.InRange(message.SentAt.Value, DateTime.UtcNow.AddMinutes(-1), DateTime.UtcNow.AddMinutes(1));
            }
        }

        [Fact]
        public async Task Kafka_reports_a_broker_it_cannot_reach()
        {
            await using IBrokerClient client = Create(new BrokerOptions { Protocol = BrokerProtocol.Kafka, Url = $"127.0.0.1:{GetFreePort()}", TlsEnabled = false });
            client.Start();

            await WaitForAsync(() => client.LastError != null, "the error");
            Assert.False(client.IsConnected);
        }

        [Fact]
        public async Task Kafka_options_follow_the_settings()
        {
            var options = new BrokerOptions { Protocol = BrokerProtocol.Kafka, Url = "hub.servicebus.windows.net", TlsEnabled = true, Username = "$ConnectionString", Password = "Endpoint=sb://" };
            ClientConfig sasl = await new KafkaBrokerClient(options, "line1", "group", null).CreateConfigAsync();
            Assert.Equal(("hub.servicebus.windows.net:9093", (SecurityProtocol?)SecurityProtocol.SaslSsl, (SaslMechanism?)SaslMechanism.Plain), (sasl.BootstrapServers, sasl.SecurityProtocol, sasl.SaslMechanism));
            Assert.Equal(("line1", "$ConnectionString", "Endpoint=sb://"), (sasl.ClientId, sasl.SaslUsername, sasl.SaslPassword));

            foreach (bool ecdsa in new[] { false, true })
            {
                options = new BrokerOptions { Protocol = BrokerProtocol.Kafka, Url = "kafka", TlsEnabled = true, UseClientCertificate = true, AllowUntrustedCertificate = true };
                ClientConfig certificate = await new KafkaBrokerClient(options, "line1", "group", () => Task.FromResult(CreateCertificate("CN=client", ecdsa))).CreateConfigAsync();
                Assert.Equal(SecurityProtocol.Ssl, certificate.SecurityProtocol);
                Assert.False(certificate.EnableSslCertificateVerification);
                Assert.StartsWith("-----BEGIN CERTIFICATE", certificate.SslCertificatePem, StringComparison.Ordinal);
                Assert.StartsWith("-----BEGIN PRIVATE KEY", certificate.SslKeyPem, StringComparison.Ordinal);
            }

            using X509Certificate2 publicOnly = X509CertificateLoader.LoadCertificate(CreateCertificate().RawData);
            await Assert.ThrowsAsync<InvalidOperationException>(() => new KafkaBrokerClient(options, "line1", "group", () => Task.FromResult(publicOnly)).CreateConfigAsync());
        }

        [Fact]
        public void Kafka_carries_cloud_event_attributes_in_headers()
        {
            Headers headers = KafkaBrokerClient.CreateHeaders(new BrokerMessage("topic", [], s_cloudEvent));

            Assert.Equal(["Content-Type", "ce_type", "ce_source"], headers.Select(h => h.Key));
            Assert.Equal("Straße 1", Encoding.UTF8.GetString(headers.GetLastBytes("ce_source")));
            Assert.True(KafkaBrokerClient.IsConnectionError(ErrorCode.Local_Transport));
            Assert.False(KafkaBrokerClient.IsConnectionError(ErrorCode.TopicAuthorizationFailed));
        }
    }
}
