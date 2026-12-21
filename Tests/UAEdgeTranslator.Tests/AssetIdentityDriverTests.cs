namespace Opc.Ua.Edge.Translator.Tests
{
    using System;
    using System.Buffers.Binary;
    using System.Collections.Generic;
    using System.IO;
    using System.Linq;
    using System.Net;
    using System.Net.Sockets;
    using System.Text;
    using System.Threading;
    using System.Threading.Tasks;
    using Lextm.SharpSnmpLib;
    using OCPPCentralSystem;
    using Opc.Ua.Edge.Translator.Models;
    using Opc.Ua.Edge.Translator.ProtocolDrivers;
    using Xunit;

    /// <summary>
    /// The drivers report the make, model and version of an asset: Modbus Read Device Identification,
    /// the MC protocol Read CPU model name, EtherNet/IP ListIdentity, the S7 order code, the SNMP
    /// ENTITY-MIB and UPS-MIB, and the OCPP BootNotification.
    /// </summary>
    public class AssetIdentityDriverTests
    {
        private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

        // Modbus Read Device Identification (function code 43, MEI type 14)

        [Fact]
        public void Modbus_request_asks_for_a_category_from_an_object()
        {
            Assert.Equal(new byte[] { 0x2B, 0x0E, 0x02, 0x00 }, ModbusDeviceIdentification.BuildRequest(ModbusDeviceIdentification.RegularCategory, 0));
        }

        [Fact]
        public void Modbus_response_carries_the_identification_objects()
        {
            ModbusDeviceIdentificationResponse response = ModbusDeviceIdentification.ParseResponse(
                IdResponse(0x01, false, 0, (0x00, "Acme"), (0x01, "P01"), (0x02, "V1.2")));

            Assert.Equal(0x01, response.ReadDeviceIdCode);
            Assert.False(response.MoreFollows);
            Assert.Equal("Acme", response.Objects[0x00]);
            Assert.Equal("P01", response.Objects[0x01]);
            Assert.Equal("V1.2", response.Objects[0x02]);
        }

        [Fact]
        public void Modbus_exception_response_reports_its_code()
        {
            ModbusExceptionResponseException ex = Assert.Throws<ModbusExceptionResponseException>(
                () => ModbusDeviceIdentification.ParseResponse(new byte[] { 0xAB, 0x02 }));

            Assert.Equal(0x2B, ex.FunctionCode);
            Assert.Equal(0x02, ex.ExceptionCode);
        }

        [Fact]
        public async Task Modbus_revision_with_binary_version_numbers_is_shown_as_dotted_decimals()
        {
            // The basic category response of a Siemens SENTRON PAC4200, which rejects the regular category with
            // exception code 2 and sends its version numbers as bytes in the revision text.
            byte[] pac4200 = Convert.FromHexString(
                "2B0E0101000003" +
                "000A" + "5349454D454E53204147" +
                "0107" + "50414334323030" +
                "021B" + "46572056" + "020304" + "202F20424C2056" + "020000" + "202F204C502056" + "020200");

            AssetIdentity identity = await ModbusDeviceIdentification.ReadAsync((pdu, _) =>
                Task.FromResult(pdu[2] == ModbusDeviceIdentification.RegularCategory ? new byte[] { 0xAB, 0x02 } : pac4200));

            Assert.Equal(new AssetIdentity("SIEMENS AG", "PAC4200", "FW V2.3.4 / BL V2.0.0 / LP V2.2.0"), identity);
        }

        [Theory]
        [InlineData(new byte[] { 0x41, 0x63, 0x6D, 0x65, 0x00, 0x00 }, "Acme")]
        [InlineData(new byte[] { 0x56, 0x01, 0x00, 0x00, 0x41 }, "V1.0.0A")]
        [InlineData(new byte[] { 0x41, 0x0D, 0x0A, 0x42 }, "A\r\nB")]
        [InlineData(new byte[] { 0x4D, 0xFC, 0x6C, 0x6C, 0x65, 0x72 }, "M\u00FCller")]
        public void Modbus_object_text_keeps_text_drops_padding_and_renders_binary_numbers(byte[] value, string expected)
        {
            Assert.Equal(expected, ModbusDeviceIdentification.DecodeObject(value));
        }

        [Theory]
        [InlineData(new byte[] { 0x03, 0x02, 0x00, 0x01 })]
        [InlineData(new byte[] { 0x2B, 0x0E, 0x01, 0x01, 0x00, 0x00, 0x01, 0x00 })]
        [InlineData(new byte[] { 0x2B, 0x0E, 0x01, 0x01, 0x00, 0x00, 0x01, 0x00, 0x05, 0x41 })]
        public void Modbus_response_that_is_not_one_or_is_truncated_is_rejected(byte[] pdu)
        {
            Assert.Throws<InvalidDataException>(() => ModbusDeviceIdentification.ParseResponse(pdu));
        }

        [Fact]
        public async Task Modbus_device_rejecting_the_regular_category_is_asked_for_the_basic_one()
        {
            List<byte[]> requests = [];

            AssetIdentity identity = await ModbusDeviceIdentification.ReadAsync((pdu, _) =>
            {
                requests.Add(pdu);
                return Task.FromResult(pdu[2] == ModbusDeviceIdentification.RegularCategory
                    ? new byte[] { 0xAB, 0x03 }
                    : IdResponse(0x01, false, 0, (0x00, "Acme"), (0x01, "P01"), (0x02, "V1.2")));
            });

            Assert.Equal(new AssetIdentity("Acme", "P01", "V1.2"), identity);
            Assert.Equal(new byte[] { 0x02, 0x01 }, requests.Select(r => r[2]).ToArray());
        }

        [Fact]
        public async Task Modbus_device_without_the_function_reports_no_identity()
        {
            int requests = 0;

            AssetIdentity identity = await ModbusDeviceIdentification.ReadAsync((_, _) =>
            {
                requests++;
                return Task.FromResult(new byte[] { 0xAB, 0x01 });
            });

            Assert.Null(identity);
            Assert.Equal(1, requests);
        }

        [Fact]
        public async Task Modbus_objects_that_do_not_fit_one_response_are_read_on()
        {
            List<byte> objectIds = [];

            AssetIdentity identity = await ModbusDeviceIdentification.ReadAsync((pdu, _) =>
            {
                objectIds.Add(pdu[3]);
                return Task.FromResult(pdu[3] == 0
                    ? IdResponse(0x02, true, 0x04, (0x00, "Acme"), (0x01, "P01"), (0x02, "V1.2"))
                    : IdResponse(0x02, false, 0, (0x04, "Pump"), (0x05, "P-100")));
            });

            Assert.Equal(new AssetIdentity("Acme", "P-100", "V1.2"), identity);
            Assert.Equal(new byte[] { 0x00, 0x04 }, objectIds.ToArray());
        }

        [Fact]
        public async Task Modbus_device_whose_next_object_does_not_advance_is_not_asked_again()
        {
            int requests = 0;

            AssetIdentity identity = await ModbusDeviceIdentification.ReadAsync((_, _) =>
            {
                requests++;
                return Task.FromResult(IdResponse(0x02, true, 0x00, (0x00, "Acme")));
            });

            Assert.Equal(new AssetIdentity("Acme", null, null), identity);
            Assert.Equal(1, requests);
        }

        [Theory]
        [InlineData("P01", "Pump", "P-100", "P-100")]
        [InlineData("P01", "Pump", null, "Pump")]
        [InlineData("P01", null, null, "P01")]
        [InlineData("P01", "Pump", "\0\0", "Pump")]
        public void Modbus_model_is_the_model_name_else_the_product_name_else_the_product_code(string productCode, string productName, string modelName, string expected)
        {
            Dictionary<byte, string> objects = new() { [ModbusDeviceIdentification.VendorName] = "Acme" };
            Add(objects, ModbusDeviceIdentification.ProductCode, productCode);
            Add(objects, ModbusDeviceIdentification.ProductName, productName);
            Add(objects, ModbusDeviceIdentification.ModelName, modelName);

            Assert.Equal(expected, ModbusDeviceIdentification.ToIdentity(objects).Model);

            static void Add(Dictionary<byte, string> objects, byte id, string value)
            {
                if (value != null)
                {
                    objects[id] = value;
                }
            }
        }

        [Fact]
        public void Modbus_RTU_CRC_matches_the_specification()
        {
            Assert.Equal(0x0A84, ModbusDeviceIdentification.Crc16(new byte[] { 0x01, 0x03, 0x00, 0x00, 0x00, 0x01 }));
        }

        [Fact]
        public async Task Modbus_TCP_frame_carries_the_transaction_and_unit()
        {
            byte[] pdu = IdResponse(0x01, false, 0, (0x00, "Acme"));
            using ScriptedStream stream = new(TcpFrame(0x0102, 7, pdu));

            byte[] response = await ModbusDeviceIdentification.TransactTcpAsync(stream, 0x0102, 7, ModbusDeviceIdentification.BuildRequest(1, 0));

            Assert.Equal(new byte[] { 0x01, 0x02, 0x00, 0x00, 0x00, 0x05, 0x07, 0x2B, 0x0E, 0x01, 0x00 }, stream.Written);
            Assert.Equal(pdu, response);
        }

        [Fact]
        public async Task Modbus_TCP_response_to_another_transaction_is_rejected()
        {
            using ScriptedStream stream = new(TcpFrame(0x0103, 7, IdResponse(0x01, false, 0, (0x00, "Acme"))));

            await Assert.ThrowsAsync<InvalidDataException>(
                () => ModbusDeviceIdentification.TransactTcpAsync(stream, 0x0102, 7, ModbusDeviceIdentification.BuildRequest(1, 0)));
        }

        [Fact]
        public async Task Modbus_RTU_frame_is_read_along_the_objects_and_checked()
        {
            byte[] pdu = IdResponse(0x01, false, 0, (0x00, "Acme"), (0x01, "P01"));
            using ScriptedStream stream = new(RtuFrame(3, pdu));

            byte[] response = await ModbusDeviceIdentification.TransactRtuAsync(stream, 3, ModbusDeviceIdentification.BuildRequest(1, 0));

            Assert.Equal(RtuFrame(3, ModbusDeviceIdentification.BuildRequest(1, 0)), stream.Written);
            Assert.Equal(pdu, response);
        }

        [Fact]
        public async Task Modbus_RTU_exception_response_is_returned_for_the_caller_to_report()
        {
            using ScriptedStream stream = new(RtuFrame(3, [0xAB, 0x01]));

            byte[] response = await ModbusDeviceIdentification.TransactRtuAsync(stream, 3, ModbusDeviceIdentification.BuildRequest(2, 0));

            Assert.Equal(new byte[] { 0xAB, 0x01 }, response);
        }

        [Fact]
        public async Task Modbus_RTU_response_with_a_wrong_CRC_is_rejected()
        {
            byte[] frame = RtuFrame(3, IdResponse(0x01, false, 0, (0x00, "Acme")));
            frame[^1] ^= 0xFF;
            using ScriptedStream stream = new(frame);

            await Assert.ThrowsAsync<InvalidDataException>(
                () => ModbusDeviceIdentification.TransactRtuAsync(stream, 3, ModbusDeviceIdentification.BuildRequest(1, 0)));
        }

        [Fact]
        public async Task Modbus_RTU_response_from_another_unit_is_rejected()
        {
            using ScriptedStream stream = new(RtuFrame(4, IdResponse(0x01, false, 0, (0x00, "Acme"))));

            await Assert.ThrowsAsync<InvalidDataException>(
                () => ModbusDeviceIdentification.TransactRtuAsync(stream, 3, ModbusDeviceIdentification.BuildRequest(1, 0)));
        }

        [Fact]
        public async Task Modbus_TCP_driver_reports_the_identity_of_the_unit_in_the_endpoint()
        {
            List<byte> units = [];
            using LoopbackServer server = new(async stream =>
            {
                while (true)
                {
                    byte[] header = new byte[7];
                    await stream.ReadExactlyAsync(header);
                    byte[] request = new byte[((header[4] << 8) | header[5]) - 1];
                    await stream.ReadExactlyAsync(request);
                    units.Add(header[6]);

                    byte[] pdu = request[2] == ModbusDeviceIdentification.RegularCategory
                        ? IdResponse(0x02, false, 0, (0x00, "Acme"), (0x01, "P01"), (0x02, "V1.2"), (0x05, "P-100"))
                        : [0xAB, 0x02];
                    await stream.WriteAsync(TcpFrame(BinaryPrimitives.ReadUInt16BigEndian(header), header[6], pdu));
                }
            });

            AssetIdentity identity = await new ModbusTCPProtocolDriver().GetAssetIdentityAsync($"modbus+tcp://127.0.0.1:{server.Port}/7");

            Assert.Equal(new AssetIdentity("Acme", "P-100", "V1.2"), identity);
            Assert.Equal(new byte[] { 7 }, units.ToArray());
        }

        // MC protocol Read CPU model name (command 0x0101)

        [Fact]
        public void MC_binary_request_reads_the_CPU_model_name()
        {
            byte[] frame = McFrames.BuildCpuModelRead(new McSettings(), McRoute(), 0, 0x0010);

            Assert.Equal(Hex("50 00 00 FF FF 03 00 06 00 10 00 01 01 00 00"), frame);
        }

        [Fact]
        public void MC_ASCII_request_reads_the_CPU_model_name()
        {
            byte[] frame = McFrames.BuildCpuModelRead(new McSettings { DataCode = McDataCode.Ascii }, McRoute(), 0, 0x0010);

            Assert.Equal("500000FF03FF00000C001001010000", Encoding.ASCII.GetString(frame));
        }

        [Fact]
        public void MC_CPU_model_is_decoded_in_binary_and_ASCII()
        {
            byte[] binary = [.. Encoding.ASCII.GetBytes("Q03UDVCPU       "), 0x66, 0x03];
            byte[] ascii = Encoding.ASCII.GetBytes("R08CPU          4801");

            Assert.Equal(new McCpuModel("Q03UDVCPU", 0x0366), McFrames.DecodeCpuModel(new McSettings(), binary));
            Assert.Equal(new McCpuModel("R08CPU", 0x4801), McFrames.DecodeCpuModel(new McSettings { DataCode = McDataCode.Ascii }, ascii));
        }

        [Fact]
        public void MC_CPU_model_of_the_wrong_length_is_rejected()
        {
            Assert.Throws<InvalidDataException>(() => McFrames.DecodeCpuModel(new McSettings(), Encoding.ASCII.GetBytes("Q03UDVCPU")));
        }

        [Fact]
        public async Task MC_client_reads_the_CPU_model_name()
        {
            byte[] data = [.. Encoding.ASCII.GetBytes("Q03UDVCPU       "), 0x66, 0x03];
            ScriptedStream stream = new(McBinaryResponse(data));
            McClient client = new(new McSettings(), McRoute(), _ => Task.FromResult<Stream>(stream));
            await using (client)
            {
                McCpuModel model = await client.ReadCpuModelAsync(0x0010, Timeout);

                Assert.Equal(new McCpuModel("Q03UDVCPU", 0x0366), model);
                Assert.Equal(Hex("50 00 00 FF FF 03 00 06 00 10 00 01 01 00 00"), stream.Written);
            }
        }

        [Fact]
        public async Task Mitsubishi_driver_reports_the_CPU_model_of_the_controller()
        {
            using LoopbackServer server = new(async stream =>
            {
                byte[] header = new byte[9];
                await stream.ReadExactlyAsync(header);
                byte[] request = new byte[header[7] | (header[8] << 8)];
                await stream.ReadExactlyAsync(request);
                Assert.Equal(McCommands.ReadCpuModel, BinaryPrimitives.ReadUInt16LittleEndian(request.AsSpan(2)));

                await stream.WriteAsync(McBinaryResponse([.. Encoding.ASCII.GetBytes("R08CPU          "), 0x01, 0x48]));
                await stream.ReadAsync(new byte[1]);
            });

            AssetIdentity identity = await new MitsubishiProtocolDriver().GetAssetIdentityAsync($"mc://127.0.0.1:{server.Port}/");

            Assert.Equal(new AssetIdentity("Mitsubishi Electric", "R08CPU", null), identity);
        }

        // EtherNet/IP ListIdentity (encapsulation command 0x63)

        [Fact]
        public void EtherNetIP_request_is_a_bare_ListIdentity_header()
        {
            byte[] request = EipListIdentity.BuildRequest();

            Assert.Equal(24, request.Length);
            Assert.Equal(0x63, BinaryPrimitives.ReadUInt16LittleEndian(request));
            Assert.All(request.Skip(2), b => Assert.Equal(0, b));
        }

        [Fact]
        public void EtherNetIP_reply_carries_the_identity_of_the_device()
        {
            EipIdentity identity = EipListIdentity.ParseResponse(ListIdentityReply(1, 32, 11, "1756-L83E/B"));

            Assert.Equal((ushort)1, identity.VendorId);
            Assert.Equal((ushort)0x0E, identity.DeviceType);
            Assert.Equal((ushort)166, identity.ProductCode);
            Assert.Equal(0x12345678u, identity.SerialNumber);
            Assert.Equal("1756-L83E/B", identity.ProductName);
            Assert.Equal("32.011", identity.Revision);
            Assert.Equal(new AssetIdentity("Rockwell Automation", "1756-L83E/B", "32.011"), identity.ToAssetIdentity());
        }

        [Fact]
        public void EtherNetIP_device_of_another_vendor_reports_no_manufacturer()
        {
            EipIdentity identity = EipListIdentity.ParseResponse(ListIdentityReply(283, 2, 5, "Gateway"));

            Assert.Null(identity.VendorName);
            Assert.Equal(new AssetIdentity(null, "Gateway", "2.005"), identity.ToAssetIdentity());
        }

        [Fact]
        public void EtherNetIP_reply_without_items_carries_no_identity()
        {
            byte[] reply = new byte[26];
            reply[0] = 0x63;
            reply[2] = 2;

            Assert.Null(EipListIdentity.ParseResponse(reply));
        }

        [Fact]
        public void EtherNetIP_reply_with_an_error_status_is_rejected()
        {
            byte[] reply = ListIdentityReply(1, 32, 11, "1756-L83E/B");
            reply[8] = 0x01;

            Assert.Throws<InvalidDataException>(() => EipListIdentity.ParseResponse(reply));
        }

        [Fact]
        public void EtherNetIP_reply_to_another_command_is_rejected()
        {
            byte[] reply = ListIdentityReply(1, 32, 11, "1756-L83E/B");
            reply[0] = 0x65;

            Assert.Throws<InvalidDataException>(() => EipListIdentity.ParseResponse(reply));
        }

        [Fact]
        public async Task Rockwell_driver_reports_the_identity_the_device_lists()
        {
            using LoopbackServer server = new(async stream =>
            {
                byte[] request = new byte[24];
                await stream.ReadExactlyAsync(request);
                Assert.Equal(EipListIdentity.Command, BinaryPrimitives.ReadUInt16LittleEndian(request));
                await stream.WriteAsync(ListIdentityReply(1, 33, 12, "1769-L33ER/B"));
                await stream.ReadAsync(new byte[1]);
            });

            AssetIdentity identity = await new RockwellProtocolDriver().GetAssetIdentityAsync($"eip://127.0.0.1:{server.Port}/1,0/");

            Assert.Equal(new AssetIdentity("Rockwell Automation", "1769-L33ER/B", "33.012"), identity);
        }

        [Fact]
        public async Task Rockwell_driver_rejects_an_endpoint_that_is_not_EtherNetIP()
        {
            await Assert.ThrowsAsync<ArgumentException>(() => new RockwellProtocolDriver().GetAssetIdentityAsync("http://127.0.0.1/"));
        }

        // S7 order code (SZL 0x0011)

        [Fact]
        public async Task Siemens_driver_reports_the_order_code_and_firmware_of_the_CPU()
        {
            using S7FakeCpu cpu = new() { OrderCode = "6ES7 516-3AN01-0AB0", FirmwareVersion = [2, 9, 4] };

            Assert.Equal(new AssetIdentity("Siemens", "6ES7 516-3AN01-0AB0", "V2.9.4"), await S7IdentityAsync(cpu));
        }

        [Fact]
        public async Task Siemens_CPU_without_a_firmware_record_reports_no_version()
        {
            using S7FakeCpu cpu = new() { OrderCode = "6ES7 315-2EH14-0AB0" };

            Assert.Equal(new AssetIdentity("Siemens", "6ES7 315-2EH14-0AB0", null), await S7IdentityAsync(cpu));
        }

        private static async Task<AssetIdentity> S7IdentityAsync(S7FakeCpu cpu)
        {
            SiemensProtocolDriver driver = new();

            // Sharp7 may miss its connect timeout on a busy machine, so ask until the CPU answers.
            DateTime deadline = DateTime.UtcNow + Timeout;
            while (true)
            {
                try
                {
                    return await driver.GetAssetIdentityAsync($"s7://127.0.0.1:{cpu.Port}/0,1/");
                }
                catch (Exception) when (DateTime.UtcNow < deadline)
                {
                    await Task.Delay(100);
                }
            }
        }

        // SNMP ENTITY-MIB and UPS-MIB

        [Fact]
        public void SNMP_identity_is_that_of_the_first_chassis()
        {
            List<Variable> classes =
            [
                new(new ObjectIdentifier(SnmpProtocolDriver.EntPhysicalEntryOid + ".5.1"), new Integer32(10)),
                new(new ObjectIdentifier(SnmpProtocolDriver.EntPhysicalEntryOid + ".5.7"), new Integer32(3)),
                new(new ObjectIdentifier(SnmpProtocolDriver.EntPhysicalEntryOid + ".5.9"), new Integer32(3))
            ];

            Assert.Equal(7u, SnmpProtocolDriver.SelectEntity(classes));
        }

        [Fact]
        public void SNMP_identity_without_a_chassis_is_that_of_the_first_entity()
        {
            List<Variable> classes =
            [
                new(new ObjectIdentifier(SnmpProtocolDriver.EntPhysicalEntryOid + ".5.4"), new Integer32(10)),
                new(new ObjectIdentifier(SnmpProtocolDriver.EntPhysicalEntryOid + ".5.5"), new Integer32(9))
            ];

            Assert.Equal(4u, SnmpProtocolDriver.SelectEntity(classes));
            Assert.Null(SnmpProtocolDriver.SelectEntity([]));
            Assert.Null(SnmpProtocolDriver.SelectEntity(null));
        }

        [Fact]
        public void SNMP_identity_objects_are_manufacturer_model_software_and_firmware()
        {
            Assert.Equal(
                new[] { ".12.7", ".13.7", ".10.7", ".9.7" }.Select(s => SnmpProtocolDriver.EntPhysicalEntryOid + s),
                SnmpProtocolDriver.EntityIdentityOids(7).Select(o => o.ToString()));
            Assert.Equal(
                new[] { ".1.0", ".2.0", ".3.0", ".4.0" }.Select(s => SnmpProtocolDriver.UpsIdentOid + s),
                SnmpProtocolDriver.UpsIdentityOids().Select(o => o.ToString()));
        }

        [Fact]
        public void SNMP_version_is_the_software_revision_else_the_firmware_revision()
        {
            AssetIdentity withSoftware = SnmpProtocolDriver.IdentityFrom(Values("Cisco", "C9300-48P", "17.9.4", "1.2"));
            AssetIdentity withFirmware = SnmpProtocolDriver.IdentityFrom(Values("APC", "Smart-UPS 1500 ", "", "UPS 09.3"));

            Assert.Equal(new AssetIdentity("Cisco", "C9300-48P", "17.9.4"), withSoftware);
            Assert.Equal(new AssetIdentity("APC", "Smart-UPS 1500", "UPS 09.3"), withFirmware);
        }

        [Fact]
        public void SNMP_agent_without_the_objects_reports_no_identity()
        {
            List<Variable> missing = SnmpProtocolDriver.EntityIdentityOids(1).Select(o => new Variable(o, new NoSuchObject())).ToList();

            Assert.Null(SnmpProtocolDriver.IdentityFrom(missing));
            Assert.Null(SnmpProtocolDriver.IdentityFrom(Values("", "", "", "")));
            Assert.Null(SnmpProtocolDriver.IdentityFrom(null));
        }

        // OCPP BootNotification

        [Fact]
        public async Task OCPP_16_charge_point_reports_the_identity_it_booted_with()
        {
            string id = "cp-" + Guid.NewGuid().ToString("N");
            try
            {
                await OCPP16Processor.ProcessRequestPayloadAsync(id, "1", "BootNotification",
                    """{"chargePointVendor":"ABB","chargePointModel":"Terra AC","firmwareVersion":"1.6.4"}""");

                Assert.Equal(new AssetIdentity("ABB", "Terra AC", "1.6.4"), await OcppIdentityAsync(id));
            }
            finally
            {
                OCPPCentralSystemAsset.ChargePoints.TryRemove(id, out _);
            }
        }

        [Fact]
        public async Task OCPP_21_charging_station_reports_the_identity_it_booted_with()
        {
            string id = "cp-" + Guid.NewGuid().ToString("N");
            try
            {
                await OCPP21Processor.ProcessRequestPayloadAsync(id, "1", "BootNotification",
                    """{"chargingStation":{"vendorName":"Alfen","model":"Eve Single","firmwareVersion":"6.4.0"},"reason":"PowerUp"}""");

                Assert.Equal(new AssetIdentity("Alfen", "Eve Single", "6.4.0"), await OcppIdentityAsync(id));
            }
            finally
            {
                OCPPCentralSystemAsset.ChargePoints.TryRemove(id, out _);
            }
        }

        [Fact]
        public async Task OCPP_charge_point_that_has_not_booted_reports_no_identity()
        {
            Assert.Null(await OcppIdentityAsync("cp-" + Guid.NewGuid().ToString("N")));
            await Assert.ThrowsAsync<ArgumentException>(() => OCPPDriverHolder.Driver.GetAssetIdentityAsync("http://charger"));
        }

        private static Task<AssetIdentity> OcppIdentityAsync(string id) => OCPPDriverHolder.Driver.GetAssetIdentityAsync("ocpp://" + id);

        // Every OCPP driver instance starts the central system's web host, so share one.
        private static class OCPPDriverHolder
        {
            public static readonly OCPPProtocolDriver Driver = new();
        }

        // helpers

        private static byte[] IdResponse(byte category, bool moreFollows, byte nextObjectId, params (byte Id, string Value)[] objects)
        {
            List<byte> pdu = [0x2B, 0x0E, category, 0x82, moreFollows ? (byte)0xFF : (byte)0x00, nextObjectId, (byte)objects.Length];
            foreach ((byte id, string value) in objects)
            {
                byte[] text = Encoding.ASCII.GetBytes(value);
                pdu.Add(id);
                pdu.Add((byte)text.Length);
                pdu.AddRange(text);
            }

            return pdu.ToArray();
        }

        private static byte[] TcpFrame(ushort transactionId, byte unitId, byte[] pdu)
        {
            byte[] frame = new byte[7 + pdu.Length];
            BinaryPrimitives.WriteUInt16BigEndian(frame, transactionId);
            BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(4), (ushort)(pdu.Length + 1));
            frame[6] = unitId;
            pdu.CopyTo(frame, 7);
            return frame;
        }

        private static byte[] RtuFrame(byte unitId, byte[] pdu)
        {
            byte[] frame = [unitId, .. pdu, 0, 0];
            ushort crc = ModbusDeviceIdentification.Crc16(frame.AsSpan(0, frame.Length - 2));
            frame[^2] = (byte)crc;
            frame[^1] = (byte)(crc >> 8);
            return frame;
        }

        private static McEndpoint McRoute() => new() { Host = "plc", Port = 5007 };

        /// <summary>A binary 3E response of the default route with end code 0.</summary>
        private static byte[] McBinaryResponse(byte[] data)
        {
            int length = data.Length + 2;
            return [0xD0, 0x00, 0x00, 0xFF, 0xFF, 0x03, 0x00, (byte)length, (byte)(length >> 8), 0x00, 0x00, .. data];
        }

        private static byte[] Hex(string hex) => Convert.FromHexString(hex.Replace(" ", string.Empty, StringComparison.Ordinal));

        /// <summary>A ListIdentity reply with one identity item of a programmable controller with product code 166.</summary>
        private static byte[] ListIdentityReply(ushort vendor, byte major, byte minor, string name)
        {
            List<byte> identity = [];
            identity.AddRange(BitConverter.GetBytes((ushort)1));
            identity.AddRange(new byte[16]);
            identity.AddRange(BitConverter.GetBytes(vendor));
            identity.AddRange(BitConverter.GetBytes((ushort)0x0E));
            identity.AddRange(BitConverter.GetBytes((ushort)166));
            identity.Add(major);
            identity.Add(minor);
            identity.AddRange(BitConverter.GetBytes((ushort)0x0030));
            identity.AddRange(BitConverter.GetBytes(0x12345678u));
            identity.Add((byte)name.Length);
            identity.AddRange(Encoding.ASCII.GetBytes(name));
            identity.Add(0x03);

            List<byte> data = [];
            data.AddRange(BitConverter.GetBytes((ushort)1));
            data.AddRange(BitConverter.GetBytes((ushort)0x0C));
            data.AddRange(BitConverter.GetBytes((ushort)identity.Count));
            data.AddRange(identity);

            byte[] reply = new byte[24 + data.Count];
            BinaryPrimitives.WriteUInt16LittleEndian(reply, EipListIdentity.Command);
            BinaryPrimitives.WriteUInt16LittleEndian(reply.AsSpan(2), (ushort)data.Count);
            data.CopyTo(reply, 24);
            return reply;
        }

        private static List<Variable> Values(params string[] values) =>
            values.Select((v, i) => new Variable(new ObjectIdentifier("1.3.6.1.2.1.47.1.1.1.1.1." + (i + 1)), new OctetString(v))).ToList();

        /// <summary>A stream that answers reads from a preset response and records what is written.</summary>
        private sealed class ScriptedStream(byte[] response) : Stream
        {
            private readonly MemoryStream _response = new(response);
            private readonly MemoryStream _written = new();

            public byte[] Written => _written.ToArray();

            public override bool CanRead => true;

            public override bool CanSeek => false;

            public override bool CanWrite => true;

            public override long Length => throw new NotSupportedException();

            public override long Position
            {
                get => throw new NotSupportedException();
                set => throw new NotSupportedException();
            }

            public override void Flush()
            {
            }

            public override int Read(byte[] buffer, int offset, int count) => _response.Read(buffer, offset, count);

            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

            public override void SetLength(long value) => throw new NotSupportedException();

            public override void Write(byte[] buffer, int offset, int count) => _written.Write(buffer, offset, count);

            protected override void Dispose(bool disposing)
            {
                if (disposing)
                {
                    _response.Dispose();
                    _written.Dispose();
                }

                base.Dispose(disposing);
            }
        }

        /// <summary>A TCP server on a free loopback port that serves each connection with a handler until the client closes it.</summary>
        private sealed class LoopbackServer : IDisposable
        {
            private readonly TcpListener _listener = new(IPAddress.Loopback, 0);

            public LoopbackServer(Func<NetworkStream, Task> serve)
            {
                _listener.Start();
                Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
                _ = AcceptAsync(serve);
            }

            public int Port { get; }

            public void Dispose() => _listener.Stop();

            private async Task AcceptAsync(Func<NetworkStream, Task> serve)
            {
                try
                {
                    while (true)
                    {
                        TcpClient client = await _listener.AcceptTcpClientAsync();
                        _ = Task.Run(async () =>
                        {
                            using (client)
                            {
                                try
                                {
                                    await serve(client.GetStream());
                                }
                                catch (Exception ex) when (ex is IOException or EndOfStreamException or ObjectDisposedException or SocketException)
                                {
                                    // the client closed the connection
                                }
                            }
                        });
                    }
                }
                catch (Exception ex) when (ex is ObjectDisposedException or SocketException)
                {
                    // the server was stopped
                }
            }
        }
    }
}
