namespace Opc.Ua.Edge.Translator.ProtocolDrivers
{
    using Opc.Ua.Edge.Translator.Interfaces;
    using Opc.Ua.Edge.Translator.Models;
    using Serilog;
    using System;
    using System.Collections.Generic;
    using System.Threading;
    using System.Text;
    using System.Threading.Tasks;
    using Viscon.Communication.Ads;
    using Viscon.Communication.Ads.Common;

    /*
    Authorize this Beckhoff ADS client for accessing the Beckhoff PLC by adding an AMS route.
    -----------------------------------------------------------------------------------------

    TwinCAT Engineering: Go to the tree item SYSTEM/Routes and add a static route.
    TwinCAT Systray: Open the context menu by right clicking the TwinCAT systray icon. (not available on Windows CE devices)
    TC2: Go to Properties/AMS Router/Remote Computers and restart TwinCAT
    TC3: Go to Router/Edit routes.
    TcAmsRemoteMgr: Windows CE devices can be configured locally (TC2 requires a TwinCAT restart). Tool location: /Hard Disk/System/TcAmsRemoteMgr.exe
    IPC Diagnose: Beckhoff IPC’s provide a web interface for diagnose and configuration.
    Further information: http://infosys.beckhoff.de/content/1033/devicemanager/index.html?id=286

    Sample AMS route:
      Name:           UA-EdgeTranslator
      AMS Net Id:     192.168.0.1.1.1 # NetId of UA-EdgeTranslator, derived from its IP address
      Address:        192.168.0.1     # IP address of UA-EdgeTranslator
      Transport Type: TCP/IP
      Remote Route:   None / Server
      Unidirectional: false
      Secure ADS:     false
    */

    public class BeckhoffAsset : IAsset
    {
        private AdsClient _adsClient = null;

        private string _endpoint = string.Empty;

        public bool IsConnected { get; private set; } = false;

        public BeckhoffAsset()
        {
        }

        /// <summary>
        /// Uses an already connected ADS client, for example one created over a custom <see cref="IAmsSocket"/>.
        /// </summary>
        public BeckhoffAsset(AdsClient adsClient)
        {
            _adsClient = adsClient ?? throw new ArgumentNullException(nameof(adsClient));
            IsConnected = true;
        }

        private void ConnectCore(string ipAddress, int port)
        {
            try
            {
                DisconnectCore();

                _endpoint = ipAddress + ":" + port.ToString();

                var addresses = ipAddress.Split(':');
                if (addresses.Length == 2)
                {
                    var localEndpoint = addresses[0] + ".1.1";
                    var remoteEndpoint = addresses[1] + ".1.1";

                    _adsClient = new AdsClient(localEndpoint, addresses[1], remoteEndpoint, (ushort)port);
                    _adsClient.RequestTimeout = AdsClient.DefaultRequestTimeout * 2;
                    _adsClient.Ams.ConnectAsync().GetAwaiter().GetResult();

                    var result = _adsClient.ReadDeviceInfoAsync().GetAwaiter().GetResult();

                    Log.Logger.Information("Connected to Beckhoff TwinCAT ADS PLC: " + result.ToString());
                    IsConnected = true;
                }
                else
                {
                    throw new ArgumentException("Expected ipAddress to contain both the local and remote AMS ip addresses, seperated by a ':'");
                }
            }
            catch (Exception ex)
            {
                Log.Logger.Error(ex.Message, ex);
            }
        }

        private void DisconnectCore()
        {
            AdsClient client = _adsClient;
            _adsClient = null;
            IsConnected = false;

            if (client == null)
            {
                return;
            }

            try
            {
                if (client.Ams.AmsSocket.Connected)
                {
                    // Release the cached symbol handles (SYM_RELEASEHND) so they do not pile up in the TwinCAT runtime.
                    using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(2));
                    client.ReleaseActiveSymhandlesAsync(timeout.Token).GetAwaiter().GetResult();
                }
            }
            catch (Exception ex)
            {
                Log.Logger.Warning("Releasing Beckhoff ADS symbol handles failed: " + ex.Message);
            }
            finally
            {
                client.ClearSymhandleDictionary();
                client.Dispose();
            }
        }

        public string GetRemoteEndpoint()
        {
            return _endpoint;
        }

        private async Task<object> ReadCoreAsync(AssetTag tag, CancellationToken cancellationToken)
        {
            object value = null;

            string[] addressParts = tag.Address.Split(['?', '&', '=']);

            if (addressParts.Length == 2)
            {
                ushort size = ushort.Parse(addressParts[1]);
                byte[] tagBytes = await WithSymbolHandleAsync(
                    addressParts[0],
                    (client, handle) => client.ReadBytesAsync(handle, size, cancellationToken),
                    cancellationToken).ConfigureAwait(false);

                if ((tagBytes != null) && (tagBytes.Length > 0))
                {
                    if (tag.Type == "Float")
                    {
                        value = BitConverter.ToSingle(tagBytes);
                    }
                    else if (tag.Type == "Boolean")
                    {
                        value = BitConverter.ToBoolean(tagBytes);
                    }
                    else if (tag.Type == "Integer")
                    {
                        // a 2-byte symbol is an INT/UINT/WORD; it is sign-extended to the Int32 of an Integer tag
                        value = (tagBytes.Length == 2) ? BitConverter.ToInt16(tagBytes) : BitConverter.ToInt32(tagBytes);
                    }
                    else if (tag.Type == "String")
                    {
                        value = Encoding.UTF8.GetString(tagBytes);
                    }
                    else
                    {
                        throw new ArgumentException("Type not supported by Beckhoff.");
                    }
                }
            }

            return value;
        }

        private async Task WriteCoreAsync(AssetTag tag, object value, CancellationToken cancellationToken)
        {
            string symbol = tag.Address?.Split(['?', '&', '='])[0];
            if (string.IsNullOrWhiteSpace(symbol))
            {
                throw new ArgumentException("Expected a Beckhoff ADS symbol name in the href, for example MAIN.someReal?4.");
            }

            byte[] tagBytes = null;

            if (tag.Type == "Float")
            {
                tagBytes = BitConverter.GetBytes(float.Parse(value.ToString()));
            }
            else if (tag.Type == "Boolean")
            {
                tagBytes = BitConverter.GetBytes(bool.Parse(value.ToString()));
            }
            else if (tag.Type == "Integer")
            {
                // TwinCAT rejects a write whose size differs from the symbol, so a 2-byte INT gets 2 bytes
                tagBytes = (GetByteCount(tag.Address) == 2)
                    ? BitConverter.GetBytes(short.Parse(value.ToString()))
                    : BitConverter.GetBytes(int.Parse(value.ToString()));
            }
            else if (tag.Type == "String")
            {
                tagBytes = Encoding.UTF8.GetBytes(value.ToString());
            }
            else
            {
                throw new ArgumentException("Type not supported by Beckhoff.");
            }

            await WithSymbolHandleAsync(
                symbol,
                async (client, handle) =>
                {
                    await client.WriteBytesAsync(handle, tagBytes, cancellationToken).ConfigureAwait(false);
                    return true;
                },
                cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// Runs an ADS operation against the handle of a symbol. The ADS client caches one handle per symbol,
        /// so repeated polls reuse it; the cached handles are released on disconnect.
        /// </summary>
        private async Task<T> WithSymbolHandleAsync<T>(string symbol, Func<AdsClient, uint, Task<T>> operation, CancellationToken cancellationToken)
        {
            AdsClient client = _adsClient ?? throw new InvalidOperationException("Not connected to the Beckhoff PLC.");
            uint handle = await client.GetSymhandleByNameAsync(symbol, cancellationToken).ConfigureAwait(false);

            try
            {
                return await operation(client, handle).ConfigureAwait(false);
            }
            catch (AdsException ex) when (IsStaleHandle(ex.ErrorCode))
            {
                // TwinCAT invalidates handles when the PLC program is downloaded again, so get a fresh one and retry once.
                try
                {
                    await client.ReleaseSymhandleAsync(handle, cancellationToken).ConfigureAwait(false);
                }
                catch (AdsException)
                {
                    // the handle is already gone on the PLC side
                }

                handle = await client.GetSymhandleByNameAsync(symbol, cancellationToken).ConfigureAwait(false);
                return await operation(client, handle).ConfigureAwait(false);
            }
        }

        private static bool IsStaleHandle(AdsError error)
        {
            return error == AdsError.SymbolNotFound
                || error == AdsError.SymbolVersionInvalid
                || error == AdsError.SymbolNotActive;
        }

        /// <summary>The byte count after the '?' of a "symbol?bytes" href, or null when there is none.</summary>
        private static int? GetByteCount(string address)
        {
            string[] addressParts = address?.Split(['?', '&', '=']);
            return ((addressParts?.Length == 2) && int.TryParse(addressParts[1], out int count)) ? count : null;
        }

        private string ExecuteActionCore(MethodState method, IList<object> inputArgs, ref IList<object> outputArgs)
        {
            return null;
        }

        public Task ConnectAsync(string ipAddress, int port, CancellationToken cancellationToken = default)
        {
            ConnectCore(ipAddress, port);
            return Task.CompletedTask;
        }

        public Task DisconnectAsync(CancellationToken cancellationToken = default)
        {
            DisconnectCore();
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            DisconnectCore();
            return ValueTask.CompletedTask;
        }

        public Task<object> ReadAsync(AssetTag tag, CancellationToken cancellationToken = default)
        {
            return ReadCoreAsync(tag, cancellationToken);
        }

        public Task WriteAsync(AssetTag tag, object value, CancellationToken cancellationToken = default)
        {
            return WriteCoreAsync(tag, value, cancellationToken);
        }

        public Task<AssetActionResult> ExecuteActionAsync(MethodState method, IList<object> inputArgs, CancellationToken cancellationToken = default)
        {
            IList<object> outputArgs = null;
            string status = ExecuteActionCore(method, inputArgs, ref outputArgs);
            return Task.FromResult(AssetActionResult.FromOutputs(status, outputArgs));
        }
    }
}
