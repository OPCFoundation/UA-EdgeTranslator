namespace Opc.Ua.Edge.Translator.Tests.Integration
{
    using Opc.Ua.Edge.Translator.Diagnostics;
    using Opc.Ua.Edge.Translator.Models;
    using Opc.Ua.Edge.Translator.Tests.TestDrivers;
    using System;
    using System.IO;
    using System.Threading;
    using System.Threading.Tasks;
    using Xunit;

    /// <summary>
    /// The dashboard asks the driver of an endpoint for the make, model and version of the asset
    /// through <see cref="DiagnosticsService.QueryAssetIdentityAsync"/>, which never fails the dialog.
    /// </summary>
    [Collection(WorkingDirectoryCollection.Name)]
    public sealed class AssetIdentityQueryTests : IAsyncLifetime
    {
        private OpcUaServerFixture _fixture;
        private DiagnosticsService _diagnostics;

        public Task InitializeAsync()
        {
            _fixture = new OpcUaServerFixture();
            _diagnostics = new DiagnosticsService();
            return Task.CompletedTask;
        }

        public async Task DisposeAsync()
        {
            if (_fixture != null)
            {
                await _fixture.DisposeAsync().ConfigureAwait(false);
                _fixture = null;
            }
        }

        private static void Register(Func<string, CancellationToken, Task<AssetIdentity>> identity)
            => Program.Drivers.Register(new NoBrowseProtocolDriver { Identity = identity });

        [Fact]
        public async Task The_identity_the_driver_reports_is_returned()
        {
            string asked = null;
            Register((endpoint, _) =>
            {
                asked = endpoint;
                return Task.FromResult(new AssetIdentity("Acme", "Sensor 9000", "1.2"));
            });

            AssetIdentity identity = await _diagnostics.QueryAssetIdentityAsync(UnbrowsableAssetTests.Endpoint, CancellationToken.None);

            Assert.Equal(new AssetIdentity("Acme", "Sensor 9000", "1.2"), identity);
            Assert.Equal(UnbrowsableAssetTests.Endpoint, asked);
        }

        [Theory]
        [InlineData(null)]
        [InlineData(" ")]
        [InlineData("nosuchprotocol://10.0.0.7/")]
        public async Task An_endpoint_without_a_driver_has_no_identity(string endpoint)
        {
            Register((_, _) => Task.FromResult(new AssetIdentity("Acme", "Sensor 9000", null)));

            Assert.Null(await _diagnostics.QueryAssetIdentityAsync(endpoint, CancellationToken.None));
        }

        [Fact]
        public async Task An_empty_identity_is_reported_as_none()
        {
            Register((_, _) => Task.FromResult(new AssetIdentity(null, null, null)));

            Assert.Null(await _diagnostics.QueryAssetIdentityAsync(UnbrowsableAssetTests.Endpoint, CancellationToken.None));
        }

        [Fact]
        public async Task A_failing_query_is_reported_as_no_identity()
        {
            Register((_, _) => Task.FromException<AssetIdentity>(new IOException("Connection refused.")));

            Assert.Null(await _diagnostics.QueryAssetIdentityAsync(UnbrowsableAssetTests.Endpoint, CancellationToken.None));
        }

        [Fact]
        public async Task A_query_that_does_not_answer_in_time_is_reported_as_no_identity()
        {
            // The driver ignores the token, so the service has to stop waiting on its own.
            TaskCompletionSource<AssetIdentity> never = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Register((_, _) => never.Task);
            _diagnostics.AssetIdentityTimeout = TimeSpan.FromMilliseconds(100);

            Assert.Null(await _diagnostics.QueryAssetIdentityAsync(UnbrowsableAssetTests.Endpoint, CancellationToken.None));
        }

        [Fact]
        public async Task Cancelling_the_query_throws()
        {
            TaskCompletionSource<AssetIdentity> never = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Register((_, _) => never.Task);
            using CancellationTokenSource cts = new();

            Task<AssetIdentity> query = _diagnostics.QueryAssetIdentityAsync(UnbrowsableAssetTests.Endpoint, cts.Token);
            await cts.CancelAsync();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => query);
        }

        [Fact]
        public void An_identity_is_trimmed_and_blank_values_are_dropped()
        {
            AssetIdentity identity = AssetIdentity.Create(" Acme\0\0", "Q03UDV ", "  ");

            Assert.Equal(new AssetIdentity("Acme", "Q03UDV", null), identity);
            Assert.Null(AssetIdentity.Create("", "\0\0", null));
        }
    }
}
