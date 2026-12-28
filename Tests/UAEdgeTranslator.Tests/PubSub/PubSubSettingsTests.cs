namespace Opc.Ua.Edge.Translator.Tests.PubSub
{
    using Opc.Ua.Edge.Translator.PubSub;
    using System;
    using System.Collections.Generic;
    using System.Linq;
    using Xunit;

    public sealed class PubSubSettingsTests
    {
        private static PubSubSettings Read(params (string Name, string Value)[] values)
        {
            Dictionary<string, string> all = values.ToDictionary(v => v.Name, v => v.Value);
            return PubSubSettings.Read(name => all.GetValueOrDefault(name));
        }

        [Fact]
        public void Both_features_are_off_by_default()
        {
            PubSubSettings settings = Read();

            Assert.False(settings.PublishingEnabled);
            Assert.False(settings.ControlEnabled);
            Assert.Equal("UAEdgeTranslator", settings.PublisherName);
            Assert.False(settings.PublishOnInterval);
            Assert.Equal(TimeSpan.FromSeconds(1), settings.SendInterval);
            Assert.Equal(262144, settings.MessageSize);
            Assert.Equal(1000, settings.QueueCapacity);
            Assert.Equal(1024L * 1024 * 1024, settings.StoreLimitBytes);
            Assert.True(settings.SendDiagnosticsMessages);
            Assert.False(settings.Broker(PubSubPath.Data).IsConfigured);
            Assert.Equal("not configured", settings.Broker(PubSubPath.Data).ToString());
            Assert.Equal("UAEdgeTranslator.data", settings.Topic(PubSubPath.Data));
        }

        [Fact]
        public void Every_path_can_use_a_protocol_of_its_own()
        {
            PubSubSettings settings = Read(
                ("PUBSUB_DATA_PROTOCOL", "Kafka"),
                ("PUBSUB_DATA_BROKER_URL", "kafka1,kafka2:9999"),
                ("PUBSUB_METADATA_PROTOCOL", "nats"),
                ("PUBSUB_METADATA_BROKER_URL", "nats.local"),
                ("PUBSUB_COMMANDS_BROKER_URL", "mqtt.local"),
                ("PUBSUB_COMMANDS_USE_TLS", "0"),
                ("PUBSUB_COMMANDS_TOPIC", "plant/commands"),
                ("PUBSUB_RESPONSES_BROKER_URL", "wss://mqtt.local/mqtt"));

            Assert.Equal(BrokerProtocol.Kafka, settings.Broker(PubSubPath.Data).Protocol);
            Assert.Equal("kafka1:9093,kafka2:9999", settings.Broker(PubSubPath.Data).BootstrapServers);
            Assert.Equal("Kafka kafka1:9093,kafka2:9999", settings.Broker(PubSubPath.Data).DisplayName);
            Assert.Equal(BrokerProtocol.NATS, settings.Broker(PubSubPath.Metadata).Protocol);
            Assert.Equal(4222, settings.Broker(PubSubPath.Metadata).Port);
            Assert.Equal("MQTT mqtt.local:1883", settings.Broker(PubSubPath.Commands).DisplayName);
            Assert.Equal("plant/commands", settings.Topic(PubSubPath.Commands));
            Assert.Equal(443, settings.Broker(PubSubPath.Responses).Port);
            Assert.True(settings.Broker(PubSubPath.Responses).UsesWebSocket);
        }

        [Fact]
        public void Paths_without_a_broker_use_the_one_of_another_path()
        {
            PubSubSettings settings = Read(
                ("PUBSUB_DATA_BROKER_URL", "data.local"),
                ("PUBSUB_COMMANDS_BROKER_URL", "commands.local"),
                ("PUBSUB_METADATA_USERNAME", "ignored"));

            Assert.Equal(settings.Broker(PubSubPath.Data), settings.Broker(PubSubPath.Metadata));
            Assert.Equal("commands.local", settings.Broker(PubSubPath.Responses).Host);
        }

        [Theory]
        [InlineData("broker.local", "1", null, true, 8883)]
        [InlineData("broker.local", "0", null, false, 1883)]
        [InlineData("broker.local:1234", "1", null, true, 1234)]
        [InlineData("broker.local:1234", "1", "5678", true, 5678)]
        [InlineData("mqtts://broker.local", "0", null, true, 8883)]
        [InlineData("ws://broker.local", "1", null, false, 80)]
        public void Port_and_encryption_follow_from_url_and_settings(string url, string useTls, string port, bool encrypted, int expected)
        {
            BrokerOptions options = Read(
                ("PUBSUB_DATA_BROKER_URL", url),
                ("PUBSUB_DATA_USE_TLS", useTls),
                ("PUBSUB_DATA_BROKER_PORT", port)).Broker(PubSubPath.Data);

            Assert.Equal("broker.local", options.Host);
            Assert.Equal(encrypted, options.UseTls);
            Assert.Equal(expected, options.Port);
        }

        [Fact]
        public void A_client_certificate_requires_an_encrypted_connection()
        {
            BrokerOptions options = Read(
                ("PUBSUB_DATA_BROKER_URL", "broker.local"),
                ("PUBSUB_DATA_USE_TLS", "0"),
                ("PUBSUB_DATA_USE_CUSTOM_CERTIFICATE", "true")).Broker(PubSubPath.Data);

            Assert.True(options.UseClientCertificate);
            Assert.True(options.UseCustomCertificate);
            Assert.True(options.UseTls);
        }

        [Fact]
        public void A_kafka_broker_without_tls_uses_the_plain_port()
        {
            BrokerOptions options = Read(
                ("PUBSUB_DATA_PROTOCOL", "Kafka"),
                ("PUBSUB_DATA_BROKER_URL", "a,b"),
                ("PUBSUB_DATA_USE_TLS", "0")).Broker(PubSubPath.Data);

            Assert.Equal("a:9092,b:9092", options.BootstrapServers);
        }

        [Fact]
        public void Values_that_are_not_valid_fall_back_to_the_defaults()
        {
            PubSubSettings settings = Read(
                ("PUBLISHING_SEND_INTERVAL", "soon"),
                ("PUBLISHING_QUEUE_CAPACITY", "0"),
                ("PUBSUB_DATA_PROTOCOL", "smoke signals"),
                ("PUBLISHING_MODE", "INTERVAL"),
                ("APP_NAME", "Line 1/A"));

            Assert.Equal(TimeSpan.FromSeconds(1), settings.SendInterval);
            Assert.Equal(1, settings.QueueCapacity);
            Assert.Equal(BrokerProtocol.MQTT, settings.Broker(PubSubPath.Data).Protocol);
            Assert.True(settings.PublishOnInterval);
            Assert.Equal("Line 1/A", settings.PublisherName);
            Assert.Equal("Line-1-A.commands", settings.Topic(PubSubPath.Commands));
        }

        [Fact]
        public void A_broker_never_shows_its_password()
        {
            BrokerOptions options = Read(
                ("PUBSUB_DATA_BROKER_URL", "nats://user:urlsecret@broker.local"),
                ("PUBSUB_DATA_USERNAME", "user"),
                ("PUBSUB_DATA_PASSWORD", " secret ")).Broker(PubSubPath.Data);

            Assert.Equal(" secret ", options.Password);
            Assert.DoesNotContain("secret", options.ToString(), StringComparison.Ordinal);
        }

        [Fact]
        public void Every_setting_belongs_to_one_of_the_two_pages()
        {
            Assert.Equal(PubSubSettings.Definitions.Count, PubSubSettings.Definitions.Select(d => d.Name).Distinct().Count());
            Assert.All(PubSubSettings.Definitions, d =>
                Assert.Contains(d.Category, PubSubSettings.PublishingCategories.Concat(PubSubSettings.ControlCategories)));
            Assert.All(PubSubSettings.Definitions.Where(d => d.Name.EndsWith("_PASSWORD", StringComparison.Ordinal)), d => Assert.True(d.IsSecret));
        }
    }
}
