// Copyright (c) Microsoft. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.

namespace LoRaWan.NetworkServer.BasicsStation
{
    using LoRaWANContainer.LoRaWan.NetworkServer.Models;
    using System;

    public sealed class BasicsStationConfigurationService
    {
        public string GetRouterConfigMessage(string devEui)
        {
            // The station chooses this name itself, so it must only ever select a router
            // configuration and never an entry of SearchDevicesResult, which holds root keys.
            string routerConfig = Opc.Ua.Edge.Translator.ProtocolDrivers.RouterConfigStore.Get(devEui);

            if (routerConfig == null)
            {
                throw new Exception($"No router configuration is available for gateway with DevEui {devEui}.");
            }

            return routerConfig;
        }

        public Region GetRegion(ulong frequencyHz)
        {
            if (frequencyHz >= 863000000 && frequencyHz <= 870000000)
            {
                return new RegionEU868();
            }
            else if (frequencyHz >= 902000000 && frequencyHz <= 928000000)
            {
                return new RegionUS915();
            }
            else if (frequencyHz >= 470000000 && frequencyHz <= 510000000)
            {
                return new RegionCN470RP1();
            }
            else if (frequencyHz >= 915000000 && frequencyHz <= 928000000)
            {
                return new RegionAU915RP1();
            }
            else if (frequencyHz >= 920000000 && frequencyHz <= 923000000)
            {
                return new RegionAS923();
            }
            else
            {
                // default to RegionEU868
                return new RegionEU868();
            }
        }
    }
}
