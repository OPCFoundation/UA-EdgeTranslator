// Copyright (c) Microsoft. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.

namespace LoRaWan.NetworkServer
{
    using System.Collections.Generic;

    /// <summary>
    /// The root keys (AppKeys) of the onboarded devices by DevEUI. They are secrets, used only to
    /// answer join requests; router configurations are kept in RouterConfigStore.
    /// </summary>
    public class SearchDevicesResult
    {
        public static readonly Dictionary<string, string> DeviceList = new();

        public static void AddDevice(DevEui devEUI, string appKey)
        {
            string index = devEUI.ToString();
            if (!DeviceList.ContainsKey(index))
            {
                DeviceList.Add(index, appKey);
            }
            else
            {
                DeviceList[index] = appKey;
            }
        }
    }
}
