namespace Opc.Ua.Edge.Translator.ProtocolDrivers.OpcClassic
{
    /// <summary>
    /// Maps OPC DA and OPC HDA qualities to OPC UA status codes and back, as the OPC Classic
    /// bindings specify (following Annex A of OPC UA Part 8 and the OPC UA COM wrappers).
    /// </summary>
    public static class OpcClassicQuality
    {
        public const short Good = 0xC0;

        /// <summary>The InfoType DataValue of a status code, required for its limit and historian bits.</summary>
        private const uint InfoTypeDataValue = 0x400;

        private const uint LimitMask = 0x300;

        public const int HdaExtraData = 0x00010000;
        public const int HdaInterpolated = 0x00020000;
        public const int HdaRaw = 0x00040000;
        public const int HdaCalculated = 0x00080000;
        public const int HdaNoBound = 0x00100000;
        public const int HdaNoData = 0x00200000;
        public const int HdaDataLost = 0x00400000;
        public const int HdaConversion = 0x00800000;
        public const int HdaPartial = 0x01000000;

        private const uint HistorianCalculated = 0x01;
        private const uint HistorianInterpolated = 0x02;
        private const uint HistorianPartial = 0x04;
        private const uint HistorianExtraData = 0x08;

        /// <summary>Returns the OPC UA status code of the 16-bit OPC DA quality <paramref name="quality"/>.</summary>
        public static uint ToStatusCode(int quality)
        {
            int bits = quality & 0xFC;
            uint code = bits switch
            {
                0xC0 => StatusCodes.Good.Code,
                0xD8 => StatusCodes.GoodLocalOverride.Code,
                0x40 => StatusCodes.Uncertain.Code,
                0x44 => StatusCodes.UncertainLastUsableValue.Code,
                0x50 => StatusCodes.UncertainSensorNotAccurate.Code,
                0x54 => StatusCodes.UncertainEngineeringUnitsExceeded.Code,
                0x58 => StatusCodes.UncertainSubNormal.Code,
                0x00 => StatusCodes.Bad.Code,
                0x04 => StatusCodes.BadConfigurationError.Code,
                0x08 => StatusCodes.BadNotConnected.Code,
                0x0C => StatusCodes.BadDeviceFailure.Code,
                0x10 => StatusCodes.BadSensorFailure.Code,
                0x14 => StatusCodes.BadOutOfService.Code,
                0x18 => StatusCodes.BadNoCommunication.Code,
                0x1C => StatusCodes.BadOutOfService.Code,
                0x20 => StatusCodes.BadWaitingForInitialData.Code,
                _ => (bits & 0xC0) switch
                {
                    0xC0 => StatusCodes.Good.Code,
                    0x40 => StatusCodes.Uncertain.Code,
                    _ => StatusCodes.Bad.Code
                }
            };

            int limit = quality & 0x03;
            if (limit != 0)
            {
                code |= InfoTypeDataValue | ((uint)limit << 8);
            }

            return code;
        }

        /// <summary>
        /// Returns the OPC UA status code of the 32-bit OPC HDA quality <paramref name="quality"/>: the
        /// historian flags that report missing data replace the status, and the others become historian bits.
        /// </summary>
        public static uint HdaToStatusCode(int quality)
        {
            if ((quality & HdaNoBound) != 0)
            {
                return StatusCodes.BadBoundNotFound.Code;
            }

            if ((quality & HdaNoData) != 0)
            {
                return StatusCodes.BadNoData.Code;
            }

            if ((quality & HdaDataLost) != 0)
            {
                return StatusCodes.BadDataLost.Code;
            }

            if ((quality & HdaConversion) != 0)
            {
                return StatusCodes.BadTypeMismatch.Code;
            }

            uint code = ToStatusCode(quality & 0xFFFF);
            uint historian = 0;
            bool hasHistorianBits = false;
            if ((quality & HdaRaw) != 0)
            {
                hasHistorianBits = true;
            }

            if ((quality & HdaCalculated) != 0)
            {
                historian |= HistorianCalculated;
                hasHistorianBits = true;
            }

            if ((quality & HdaInterpolated) != 0)
            {
                historian |= HistorianInterpolated;
                hasHistorianBits = true;
            }

            if ((quality & HdaExtraData) != 0)
            {
                historian |= HistorianExtraData;
                hasHistorianBits = true;
            }

            if ((quality & HdaPartial) != 0)
            {
                historian |= HistorianPartial;
                hasHistorianBits = true;
            }

            return hasHistorianBits ? code | InfoTypeDataValue | historian : code;
        }

        /// <summary>Returns the OPC DA quality of an OPC UA status code, the inverse of <see cref="ToStatusCode"/>.</summary>
        public static short ToQuality(uint statusCode)
        {
            uint code = statusCode & 0xFFFF0000;
            int quality;
            if (code == StatusCodes.GoodLocalOverride.Code)
            {
                quality = 0xD8;
            }
            else if (code == StatusCodes.UncertainLastUsableValue.Code)
            {
                quality = 0x44;
            }
            else if (code == StatusCodes.UncertainSensorNotAccurate.Code)
            {
                quality = 0x50;
            }
            else if (code == StatusCodes.UncertainEngineeringUnitsExceeded.Code)
            {
                quality = 0x54;
            }
            else if (code == StatusCodes.UncertainSubNormal.Code)
            {
                quality = 0x58;
            }
            else if (code == StatusCodes.BadConfigurationError.Code)
            {
                quality = 0x04;
            }
            else if (code == StatusCodes.BadNotConnected.Code)
            {
                quality = 0x08;
            }
            else if (code == StatusCodes.BadDeviceFailure.Code)
            {
                quality = 0x0C;
            }
            else if (code == StatusCodes.BadSensorFailure.Code)
            {
                quality = 0x10;
            }
            else if (code == StatusCodes.BadNoCommunication.Code)
            {
                quality = 0x18;
            }
            else if (code == StatusCodes.BadOutOfService.Code)
            {
                quality = 0x1C;
            }
            else if (code == StatusCodes.BadWaitingForInitialData.Code)
            {
                quality = 0x20;
            }
            else
            {
                quality = StatusCode.IsGood(statusCode) ? 0xC0 : StatusCode.IsUncertain(statusCode) ? 0x40 : 0x00;
            }

            if ((statusCode & InfoTypeDataValue) != 0)
            {
                quality |= (int)((statusCode & LimitMask) >> 8);
            }

            return (short)quality;
        }
    }
}
