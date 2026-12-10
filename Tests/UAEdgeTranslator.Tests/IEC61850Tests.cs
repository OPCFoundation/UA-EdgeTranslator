namespace UAEdgeTranslator.Tests
{
    using System;
    using System.Diagnostics;
    using System.IO;
    using System.Linq;
    using System.Net;
    using System.Net.Sockets;
    using System.Reflection;
    using System.Runtime.InteropServices;
    using System.Threading;
    using System.Threading.Tasks;
    using IEC61850.Client;
    using IEC61850.Common;
    using Newtonsoft.Json;
    using Opc.Ua.Edge.Translator.Interfaces;
    using Opc.Ua.Edge.Translator.Models;
    using Opc.Ua.Edge.Translator.ProtocolDrivers;
    using Xunit;

    /// <summary>
    /// The IEC 61850 driver: endpoint and address parsing, type mapping and value conversion, the native
    /// library resolution, and browse/read/write against an in-process libiec61850 server.
    /// </summary>
    public class IEC61850Tests
    {
        // endpoints

        [Theory]
        [InlineData("iec61850://192.168.1.10", "192.168.1.10", 102)]
        [InlineData("iec61850://192.168.1.10:10102", "192.168.1.10", 10102)]
        [InlineData("iec61850://192.168.1.10:10102/", "192.168.1.10", 10102)]
        [InlineData("IEC61850://ied.local:102", "ied.local", 102)]
        [InlineData("iec61850://[fd00::1]:1102", "fd00::1", 1102)]
        [InlineData("192.168.1.10", "192.168.1.10", 102)]
        [InlineData("192.168.1.10:0", "192.168.1.10", 102)]
        [InlineData("ied.local:1102", "ied.local", 1102)]
        [InlineData("[fd00::1]:1102", "fd00::1", 1102)]
        [InlineData("fd00::1", "fd00::1", 102)]
        public void Endpoint_TryParse_AcceptsUrisAndHostPorts(string endpoint, string expectedHost, int expectedPort)
        {
            Assert.True(IEC61850Endpoint.TryParse(endpoint, out string host, out int port));
            Assert.Equal(expectedHost, host);
            Assert.Equal(expectedPort, port);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("   ")]
        [InlineData("modbus://192.168.1.10:502")]
        [InlineData("iec61850://192.168.1.10/LD0")]
        [InlineData("iec61850://192.168.1.10?x=1")]
        [InlineData("192.168.1.10:port")]
        [InlineData("192.168.1.10:70000")]
        [InlineData("[fd00::1")]
        [InlineData("[fd00::1]x")]
        [InlineData("host/path")]
        public void Endpoint_TryParse_RejectsInvalidEndpoints(string endpoint)
        {
            Assert.False(IEC61850Endpoint.TryParse(endpoint, out string host, out _));
            Assert.Null(host);
        }

        [Theory]
        [InlineData("192.168.1.10", 102, "iec61850://192.168.1.10:102")]
        [InlineData("ied.local", 1102, "iec61850://ied.local:1102")]
        [InlineData("fd00::1", 102, "iec61850://[fd00::1]:102")]
        public void Endpoint_ToUri_FormatsHostAndPort(string host, int port, string expected)
        {
            string uri = IEC61850Endpoint.ToUri(host, port);

            Assert.Equal(expected, uri);
            Assert.True(IEC61850Endpoint.TryParse(uri, out _, out int parsedPort));
            Assert.Equal(port, parsedPort);
        }

        // addresses

        [Theory]
        [InlineData("myLD/GGIO1.AnIn1.mag.f?fc=MX", "myLD/GGIO1.AnIn1.mag.f", FunctionalConstraint.MX)]
        [InlineData("myLD/GGIO1.AnIn1.mag.f?fc=mx", "myLD/GGIO1.AnIn1.mag.f", FunctionalConstraint.MX)]
        [InlineData("myLD/GGIO1.AnIn1.mag.f[MX]", "myLD/GGIO1.AnIn1.mag.f", FunctionalConstraint.MX)]
        [InlineData(" myLD/GGIO1.Ind1.stVal?other=1&fc=ST ", "myLD/GGIO1.Ind1.stVal", FunctionalConstraint.ST)]
        [InlineData("myLD/GGIO1.SetPt1.setMag.f", "myLD/GGIO1.SetPt1.setMag.f", FunctionalConstraint.SP)]
        [InlineData("myLD/GGIO1.NamPlt.vendor?fc=DC", "myLD/GGIO1.NamPlt.vendor", FunctionalConstraint.DC)]
        public void Address_TryParse_ReadsReferenceAndFunctionalConstraint(string href, string expectedReference, FunctionalConstraint expectedFc)
        {
            Assert.True(IEC61850Address.TryParse(href, out IEC61850Address address));
            Assert.Equal(expectedReference, address.ObjectReference);
            Assert.Equal(expectedFc, address.FunctionalConstraint);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("?fc=MX")]
        [InlineData("myLD/GGIO1.AnIn1.mag.f?fc=XX")]
        [InlineData("myLD/GGIO1.AnIn1.mag.f?fc=1")]
        [InlineData("myLD/GGIO1.AnIn1.mag.f?fc=ALL")]
        [InlineData("myLD/GGIO1.AnIn1.mag.f[MX")]
        [InlineData("myLD/GGIO1.AnIn1.mag.f[MX]?fc=ST")]
        [InlineData("my LD/GGIO1.AnIn1.mag.f?fc=MX")]
        public void Address_Parse_RejectsInvalidHrefs(string href)
        {
            Assert.False(IEC61850Address.TryParse(href, out _));
            Assert.Throws<ArgumentException>(() => IEC61850Address.Parse(href));
        }

        [Fact]
        public void Address_ToHref_RoundTrips()
        {
            IEC61850Address address = IEC61850Address.Parse("myLD/GGIO1.AnIn1.mag.f[MX]");

            Assert.Equal("myLD/GGIO1.AnIn1.mag.f?fc=MX", address.ToHref());
            Assert.Equal(address, IEC61850Address.Parse(address.ToHref()));
        }

        // native library

        [Theory]
        [InlineData("WINDOWS", Architecture.X64, "runtimes/win-x64/native/iec61850.dll")]
        [InlineData("WINDOWS", Architecture.X86, "runtimes/win-x86/native/iec61850.dll")]
        [InlineData("WINDOWS", Architecture.Arm64, "runtimes/win-arm64/native/iec61850.dll")]
        [InlineData("LINUX", Architecture.X64, "runtimes/linux-x64/native/libiec61850.so")]
        [InlineData("LINUX", Architecture.Arm64, "runtimes/linux-arm64/native/libiec61850.so")]
        [InlineData("OSX", Architecture.Arm64, "runtimes/osx-arm64/native/libiec61850.dylib")]
        public void NativeLibrary_GetRelativePath_UsesRuntimeIdentifierLayout(string os, Architecture architecture, string expected)
        {
            Assert.Equal(expected, IEC61850NativeLibrary.GetRelativePath(OSPlatform.Create(os), architecture).Replace('\\', '/'));
        }

        [Theory]
        [InlineData("win-x64", "iec61850.dll")]
        [InlineData("win-x86", "iec61850.dll")]
        [InlineData("win-arm64", "iec61850.dll")]
        [InlineData("linux-x64", "libiec61850.so")]
        [InlineData("linux-arm64", "libiec61850.so")]
        public void NativeLibrary_IsDeployedForEverySupportedRuntime(string rid, string fileName)
        {
            string path = Path.Combine(DriverDirectory, "runtimes", rid, "native", fileName);

            Assert.True(File.Exists(path), $"{path} is missing");
            Assert.True(new FileInfo(path).Length > 100_000);
        }

        [Fact]
        public void NativeLibrary_LoadsForTheCurrentProcess()
        {
            IEC61850NativeLibrary.Register();
            IEC61850NativeLibrary.Register();

            Assert.True(File.Exists(Path.Combine(DriverDirectory, IEC61850NativeLibrary.CurrentRelativePath)));

            using MmsValue value = new(1.5f);
            Assert.Equal(MmsType.MMS_FLOAT, value.GetType());
            Assert.Equal(1.5f, value.ToFloat());
        }

        [Fact]
        public void DriverAssembly_IsNotOptimized_ToAvoidX86PInvokeJitBug()
        {
            // see IEC61850.csproj and https://github.com/dotnet/runtime/issues/137798
            DebuggableAttribute debuggable = typeof(IedConnection).Assembly.GetCustomAttribute<DebuggableAttribute>();

            Assert.NotNull(debuggable);
            Assert.True(debuggable.IsJITOptimizerDisabled);
        }

        [Fact]
        public async Task Asset_ConnectToClosedPort_ThrowsAndStaysDisconnected()
        {
            await using IEC61850Asset asset = new();

            await Assert.ThrowsAsync<IedConnectionException>(() => asset.ConnectAsync("127.0.0.1", GetFreeTcpPort()));
            Assert.False(asset.IsConnected);
        }

        [Fact]
        public async Task Asset_ReadWithoutConnection_Throws()
        {
            await using IEC61850Asset asset = new();
            AssetTag tag = new() { Name = "x", Address = "LD/LN.DO.DA?fc=MX", Type = "Float" };

            await Assert.ThrowsAsync<InvalidOperationException>(() => asset.ReadAsync(tag));
            await Assert.ThrowsAsync<InvalidOperationException>(() => asset.WriteAsync(tag, 1.0f));
        }

        // type mapping and value conversion

        [Theory]
        [InlineData(MmsType.MMS_BOOLEAN, 0, TypeEnum.Boolean, TypeString.Boolean)]
        [InlineData(MmsType.MMS_INTEGER, 32, TypeEnum.Integer, TypeString.Integer)]
        [InlineData(MmsType.MMS_INTEGER, 64, TypeEnum.Integer, TypeString.Long)]
        [InlineData(MmsType.MMS_UNSIGNED, 16, TypeEnum.Integer, TypeString.UnsignedShort)]
        [InlineData(MmsType.MMS_UNSIGNED, 32, TypeEnum.Integer, TypeString.Long)]
        [InlineData(MmsType.MMS_BIT_STRING, 13, TypeEnum.Integer, TypeString.Long)]
        [InlineData(MmsType.MMS_FLOAT, 32, TypeEnum.Number, TypeString.Float)]
        [InlineData(MmsType.MMS_FLOAT, 64, TypeEnum.Number, TypeString.Double)]
        [InlineData(MmsType.MMS_VISIBLE_STRING, 0, TypeEnum.String, TypeString.String)]
        [InlineData(MmsType.MMS_STRING, 0, TypeEnum.String, TypeString.String)]
        [InlineData(MmsType.MMS_UTC_TIME, 0, TypeEnum.String, TypeString.DateTime)]
        public void Driver_TryMapType_MapsBasicTypes(MmsType type, int size, TypeEnum expectedProperty, TypeString expectedForm)
        {
            Assert.True(IEC61850ProtocolDriver.TryMapType(type, size, out TypeEnum propertyType, out TypeString formType));
            Assert.Equal(expectedProperty, propertyType);
            Assert.Equal(expectedForm, formType);
        }

        [Theory]
        [InlineData(MmsType.MMS_STRUCTURE)]
        [InlineData(MmsType.MMS_ARRAY)]
        [InlineData(MmsType.MMS_OCTET_STRING)]
        public void Driver_TryMapType_SkipsUnsupportedTypes(MmsType type)
        {
            Assert.False(IEC61850ProtocolDriver.TryMapType(type, 0, out _, out _));
        }

        [Fact]
        public void Driver_CreateProperty_OnlySetpointsAreWritable()
        {
            Property measured = IEC61850ProtocolDriver.CreateProperty(new IEC61850Address("LD/GGIO1.AnIn1.mag.f", FunctionalConstraint.MX), TypeEnum.Number, TypeString.Float);
            Property setpoint = IEC61850ProtocolDriver.CreateProperty(new IEC61850Address("LD/GGIO1.SetPt1.setMag.f", FunctionalConstraint.SP), TypeEnum.Number, TypeString.Float);

            Assert.True(measured.ReadOnly);
            Assert.DoesNotContain(Op.Writeproperty, Assert.IsType<GenericForm>(Assert.Single(measured.Forms)).Op);
            Assert.False(setpoint.ReadOnly);
            GenericForm form = Assert.IsType<GenericForm>(Assert.Single(setpoint.Forms));
            Assert.Contains(Op.Writeproperty, form.Op);
            Assert.Equal("LD/GGIO1.SetPt1.setMag.f?fc=SP", form.Href);
            Assert.Equal(TypeString.Float, form.Type);
        }

        [Fact]
        public void Driver_CreatePropertyName_IsUniquePerFunctionalConstraint()
        {
            Assert.Equal("LD0_GGIO1_AnIn1_mag_f_MX", IEC61850ProtocolDriver.CreatePropertyName("LD0/GGIO1.AnIn1.mag.f", FunctionalConstraint.MX));
            Assert.NotEqual(
                IEC61850ProtocolDriver.CreatePropertyName("LD0/GGIO1.Mod.stVal", FunctionalConstraint.ST),
                IEC61850ProtocolDriver.CreatePropertyName("LD0/GGIO1.Mod.stVal", FunctionalConstraint.SP));
        }

        [Fact]
        public void ValueConverter_ConvertTo_UsesFormTypeAndInvariantCulture()
        {
            Assert.Equal(1.5f, IEC61850ValueConverter.ConvertTo(1.5d, "Float"));
            Assert.Equal(1.5d, IEC61850ValueConverter.ConvertTo("1.5", "Double"));
            Assert.Equal(true, IEC61850ValueConverter.ConvertTo(true, "Boolean"));
            Assert.Equal(42, IEC61850ValueConverter.ConvertTo(42L, "Integer"));
            Assert.Equal((ushort)42, IEC61850ValueConverter.ConvertTo(42L, "UnsignedShort"));
            Assert.Equal(42L, IEC61850ValueConverter.ConvertTo(42, "Long"));
            Assert.Equal("2.5", IEC61850ValueConverter.ConvertTo(2.5d, "String"));
            Assert.Equal(7L, IEC61850ValueConverter.ConvertTo(7L, "Unknown"));
            Assert.Throws<OverflowException>(() => IEC61850ValueConverter.ConvertTo(70000L, "UnsignedShort"));
        }

        [Fact]
        public void ValueConverter_MmsValueRoundTrips_KeepTheServerType()
        {
            IEC61850NativeLibrary.Register();

            using MmsValue float32 = new(21.5f);
            Assert.Equal(21.5d, IEC61850ValueConverter.ToClrValue(float32));
            using MmsValue newFloat = IEC61850ValueConverter.ToMmsValue(42.25d, float32);
            Assert.Equal(MmsType.MMS_FLOAT, newFloat.GetType());
            Assert.Equal(42.25f, newFloat.ToFloat());
            Assert.Equal(21.5f, float32.ToFloat());

            using MmsValue float64 = new(1.0d);
            using MmsValue newDouble = IEC61850ValueConverter.ToMmsValue(0.1d, float64);
            Assert.Equal(0.1d, newDouble.ToDouble());

            using MmsValue boolean = new(false);
            Assert.Equal(false, IEC61850ValueConverter.ToClrValue(boolean));
            using MmsValue newBoolean = IEC61850ValueConverter.ToMmsValue("true", boolean);
            Assert.True(newBoolean.GetBoolean());

            using MmsValue integer = new(7L);
            Assert.Equal(7L, IEC61850ValueConverter.ToClrValue(integer));
            using MmsValue newInteger = IEC61850ValueConverter.ToMmsValue(-3, integer);
            Assert.Equal(-3L, newInteger.ToInt64());

            using MmsValue text = new("abc");
            Assert.Equal("abc", IEC61850ValueConverter.ToClrValue(text));
            Assert.Equal("abc", IEC61850ValueConverter.ToTagValue(text, "String"));
        }

        // driver

        [Theory]
        [InlineData("not an endpoint/")]
        [InlineData("modbus://127.0.0.1:502")]
        public async Task Driver_Browse_RejectsInvalidEndpoints(string endpoint)
        {
            await Assert.ThrowsAsync<ArgumentException>(() => new IEC61850ProtocolDriver().BrowseAndGenerateTDAsync("ied", endpoint));
        }

        [Fact]
        public async Task Driver_CreateAndConnect_RejectsBaseWithoutScheme()
        {
            ThingDescription td = new() { Base = "127.0.0.1:102" };

            await Assert.ThrowsAsync<ArgumentException>(() => new IEC61850ProtocolDriver().CreateAndConnectAssetAsync(td));
        }

        [Fact]
        public void Driver_CreateTag_RejectsInvalidHrefsAndNormalizesValidOnes()
        {
            IEC61850ProtocolDriver driver = new();
            ThingDescription td = new() { Base = "iec61850://127.0.0.1:102" };

            Assert.Throws<ArgumentException>(() => driver.CreateTag(td, "{\"href\":\"LD/LN.DO.DA?fc=XX\",\"type\":\"Float\"}", "ied", 1, "x", null, null));

            AssetTag tag = driver.CreateTag(td, "{\"href\":\"LD/LN.DO.DA[MX]\",\"type\":\"Float\",\"pollingTime\":500}", "ied", 1, "x", "nsu=urn:test;i=1", null);
            Assert.Equal("LD/LN.DO.DA?fc=MX", tag.Address);
            Assert.Equal("Float", tag.Type);
            Assert.Equal(500, tag.PollingInterval);
            Assert.Equal("x", tag.Name);
            Assert.Equal("nsu=urn:test;i=1", tag.MappedUAExpandedNodeID);
        }

        [Fact]
        public async Task Driver_BrowseReadAndWrite_AgainstInProcessServer()
        {
            using TestIedServer server = new();
            IEC61850ProtocolDriver driver = new();

            ThingDescription browsed = await driver.BrowseAndGenerateTDAsync("ied", IEC61850Endpoint.ToUri("127.0.0.1", server.Port));

            Assert.Equal(IEC61850Endpoint.ToUri("127.0.0.1", server.Port), browsed.Base);
            Assert.Contains("TESTLD0_GGIO1_AnIn1_instMag_f_MX", browsed.Properties.Keys);
            Assert.Contains("TESTLD0_GGIO1_AnIn1_q_MX", browsed.Properties.Keys);
            Assert.Contains("TESTLD0_GGIO1_AnIn1_t_MX", browsed.Properties.Keys);
            Assert.Contains("TESTLD0_GGIO1_SetPt1_setMag_f_SP", browsed.Properties.Keys);
            Assert.Contains("TESTLD0_GGIO1_Ind1_stVal_ST", browsed.Properties.Keys);
            Assert.Contains("TESTLD0_GGIO1_Cnt1_stVal_ST", browsed.Properties.Keys);

            // configuration and description attributes are not browsed
            Assert.DoesNotContain(browsed.Properties.Keys, name => name.EndsWith("_CF", StringComparison.Ordinal) || name.EndsWith("_DC", StringComparison.Ordinal));

            Assert.True(browsed.Properties["TESTLD0_GGIO1_AnIn1_instMag_f_MX"].ReadOnly);
            Assert.False(browsed.Properties["TESTLD0_GGIO1_SetPt1_setMag_f_SP"].ReadOnly);

            // the server passes forms as JSON, so round-trip the TD as the translator does
            ThingDescription td = JsonConvert.DeserializeObject<ThingDescription>(JsonConvert.SerializeObject(browsed));

            AssetConnection connection = await driver.CreateAndConnectAssetAsync(td);
            await using IAsset asset = connection.Asset;

            Assert.True(asset.IsConnected);
            Assert.Equal(IEC61850Endpoint.ToUri("127.0.0.1", server.Port), asset.GetRemoteEndpoint());

            AssetTag measured = CreateTag(driver, td, "TESTLD0_GGIO1_AnIn1_instMag_f_MX");
            AssetTag setpoint = CreateTag(driver, td, "TESTLD0_GGIO1_SetPt1_setMag_f_SP");
            AssetTag indication = CreateTag(driver, td, "TESTLD0_GGIO1_Ind1_stVal_ST");
            AssetTag counter = CreateTag(driver, td, "TESTLD0_GGIO1_Cnt1_stVal_ST");

            Assert.Equal("Float", measured.Type);
            Assert.Equal("Boolean", indication.Type);
            Assert.Equal("Integer", counter.Type);

            Assert.Equal(21.5f, await asset.ReadAsync(measured));
            Assert.Equal(true, await asset.ReadAsync(indication));
            Assert.Equal(-42, await asset.ReadAsync(counter));

            server.UpdateFloat("TESTLD0/GGIO1.AnIn1.instMag.f", 23.75f);
            Assert.Equal(23.75f, await asset.ReadAsync(measured));

            await asset.WriteAsync(setpoint, 12.5d);
            Assert.Equal(12.5f, server.GetFloat("TESTLD0/GGIO1.SetPt1.setMag.f"));
            Assert.Equal(12.5f, await asset.ReadAsync(setpoint));

            await asset.WriteAsync(setpoint, "7.25");
            Assert.Equal(7.25f, server.GetFloat("TESTLD0/GGIO1.SetPt1.setMag.f"));

            // measured values are read-only on the server
            await Assert.ThrowsAsync<IedConnectionException>(() => asset.WriteAsync(measured, 1.0f));
            Assert.True(asset.IsConnected);

            // an unknown attribute is an error, but the connection survives
            AssetTag missing = new() { Name = "missing", Address = "TESTLD0/GGIO1.AnIn9.instMag.f?fc=MX", Type = "Float" };
            await Assert.ThrowsAnyAsync<Exception>(() => asset.ReadAsync(missing));
            Assert.True(asset.IsConnected);

            await asset.DisconnectAsync();
            Assert.False(asset.IsConnected);
            await Assert.ThrowsAsync<InvalidOperationException>(() => asset.ReadAsync(measured));

            // reconnect as UANodeManager does, with the host and port of the remote endpoint
            Uri endpoint = new(asset.GetRemoteEndpoint());
            await asset.ConnectAsync(endpoint.Host, endpoint.Port);
            Assert.True(asset.IsConnected);
            Assert.Equal(23.75f, await asset.ReadAsync(measured));
        }

        [Fact]
        public async Task Asset_ServerStops_ReadFailsAndMarksDisconnected()
        {
            TestIedServer server = new();
            await using IEC61850Asset asset = new();
            AssetTag measured = new() { Name = "m", Address = "TESTLD0/GGIO1.AnIn1.instMag.f?fc=MX", Type = "Float" };

            try
            {
                await asset.ConnectAsync("127.0.0.1", server.Port);
                Assert.Equal(21.5f, await asset.ReadAsync(measured));
            }
            finally
            {
                server.Dispose();
            }

            await Assert.ThrowsAsync<IedConnectionException>(() => asset.ReadAsync(measured));
            Assert.False(asset.IsConnected);
        }

        private static AssetTag CreateTag(IEC61850ProtocolDriver driver, ThingDescription td, string property)
        {
            return driver.CreateTag(td, td.Properties[property].Forms[0], "ied", 1, property, null, null);
        }

        private static string DriverDirectory => Path.GetDirectoryName(typeof(IEC61850ProtocolDriver).Assembly.Location);

        private static int GetFreeTcpPort()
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

        /// <summary>
        /// A libiec61850 server with the dynamic model TEST/LD0/GGIO1: AnIn1 (SAV, MX float), SetPt1 (ASG, SP float),
        /// Ind1 (SPS, ST boolean) and Cnt1 (INS, ST int32), listening on a free loopback port.
        /// </summary>
        private sealed class TestIedServer : IDisposable
        {
            private readonly IntPtr _model;
            private IntPtr _server;

            public TestIedServer()
            {
                ServerNativeMethods.Register();

                _model = ServerNativeMethods.IedModel_create("TEST");
                IntPtr ld = ServerNativeMethods.LogicalDevice_create("LD0", _model);
                IntPtr ln = ServerNativeMethods.LogicalNode_create("GGIO1", ld);
                ServerNativeMethods.CDC_SAV_create("AnIn1", ln, 0, false);
                ServerNativeMethods.CDC_ASG_create("SetPt1", ln, 0, false);
                ServerNativeMethods.CDC_SPS_create("Ind1", ln, 0);
                ServerNativeMethods.CDC_INS_create("Cnt1", ln, 0);

                _server = ServerNativeMethods.IedServer_create(_model);
                ServerNativeMethods.IedServer_setLocalIpAddress(_server, "127.0.0.1");

                UpdateFloat("TESTLD0/GGIO1.AnIn1.instMag.f", 21.5f);
                UpdateFloat("TESTLD0/GGIO1.SetPt1.setMag.f", 1.0f);
                ServerNativeMethods.IedServer_updateBooleanAttributeValue(_server, GetAttribute("TESTLD0/GGIO1.Ind1.stVal"), true);
                ServerNativeMethods.IedServer_updateInt32AttributeValue(_server, GetAttribute("TESTLD0/GGIO1.Cnt1.stVal"), -42);

                for (int attempt = 0; ; attempt++)
                {
                    Port = GetFreeTcpPort();
                    ServerNativeMethods.IedServer_start(_server, Port);
                    if (ServerNativeMethods.IedServer_isRunning(_server))
                    {
                        break;
                    }

                    if (attempt == 5)
                    {
                        Dispose();
                        throw new InvalidOperationException("The IEC 61850 test server did not start.");
                    }
                }
            }

            public int Port { get; private set; }

            public void UpdateFloat(string reference, float value)
            {
                ServerNativeMethods.IedServer_updateFloatAttributeValue(_server, GetAttribute(reference), value);
            }

            public float GetFloat(string reference)
            {
                return ServerNativeMethods.IedServer_getFloatAttributeValue(_server, GetAttribute(reference));
            }

            public void Dispose()
            {
                if (_server != IntPtr.Zero)
                {
                    ServerNativeMethods.IedServer_stop(_server);
                    ServerNativeMethods.IedServer_destroy(_server);
                    _server = IntPtr.Zero;
                    ServerNativeMethods.IedModel_destroy(_model);
                }
            }

            private IntPtr GetAttribute(string reference)
            {
                IntPtr attribute = ServerNativeMethods.IedModel_getModelNodeByObjectReference(_model, reference);
                Assert.NotEqual(IntPtr.Zero, attribute);
                return attribute;
            }
        }

        /// <summary>The libiec61850 server API, which the C# client wrapper of the driver does not include.</summary>
        private static class ServerNativeMethods
        {
            private const string Library = IEC61850NativeLibrary.LibraryName;

            private static int _registered;

            /// <summary>Resolves the library of this test assembly to the copy deployed with the driver.</summary>
            public static void Register()
            {
                if (Interlocked.Exchange(ref _registered, 1) == 0)
                {
                    NativeLibrary.SetDllImportResolver(typeof(ServerNativeMethods).Assembly, Resolve);
                }
            }

            private static IntPtr Resolve(string libraryName, Assembly assembly, DllImportSearchPath? searchPath)
            {
                return libraryName == Library
                    ? NativeLibrary.Load(Path.Combine(DriverDirectory, IEC61850NativeLibrary.CurrentRelativePath))
                    : IntPtr.Zero;
            }

            [DllImport(Library, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
            public static extern IntPtr IedModel_create(string name);

            [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
            public static extern void IedModel_destroy(IntPtr model);

            [DllImport(Library, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
            public static extern IntPtr LogicalDevice_create(string name, IntPtr parent);

            [DllImport(Library, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
            public static extern IntPtr LogicalNode_create(string name, IntPtr parent);

            [DllImport(Library, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
            public static extern IntPtr CDC_SAV_create(string name, IntPtr parent, uint options, [MarshalAs(UnmanagedType.I1)] bool isIntegerNotFloat);

            [DllImport(Library, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
            public static extern IntPtr CDC_ASG_create(string name, IntPtr parent, uint options, [MarshalAs(UnmanagedType.I1)] bool isIntegerNotFloat);

            [DllImport(Library, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
            public static extern IntPtr CDC_SPS_create(string name, IntPtr parent, uint options);

            [DllImport(Library, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
            public static extern IntPtr CDC_INS_create(string name, IntPtr parent, uint options);

            [DllImport(Library, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
            public static extern IntPtr IedModel_getModelNodeByObjectReference(IntPtr model, string objectReference);

            [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
            public static extern IntPtr IedServer_create(IntPtr model);

            [DllImport(Library, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
            public static extern void IedServer_setLocalIpAddress(IntPtr server, string localIpAddress);

            [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
            public static extern void IedServer_start(IntPtr server, int tcpPort);

            [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
            [return: MarshalAs(UnmanagedType.I1)]
            public static extern bool IedServer_isRunning(IntPtr server);

            [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
            public static extern void IedServer_stop(IntPtr server);

            [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
            public static extern void IedServer_destroy(IntPtr server);

            [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
            public static extern void IedServer_updateFloatAttributeValue(IntPtr server, IntPtr dataAttribute, float value);

            [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
            public static extern float IedServer_getFloatAttributeValue(IntPtr server, IntPtr dataAttribute);

            [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
            public static extern void IedServer_updateBooleanAttributeValue(IntPtr server, IntPtr dataAttribute, [MarshalAs(UnmanagedType.I1)] bool value);

            [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
            public static extern void IedServer_updateInt32AttributeValue(IntPtr server, IntPtr dataAttribute, int value);
        }
    }
}
