namespace Opc.Ua.Edge.Translator.ProtocolDrivers
{
    using IEC61850.Client;
    using IEC61850.Common;
    using Newtonsoft.Json;
    using Opc.Ua.Edge.Translator.Interfaces;
    using Opc.Ua.Edge.Translator.Models;
    using Serilog;
    using System;
    using System.Collections.Generic;
    using System.Threading;
    using System.Threading.Tasks;

    public class IEC61850ProtocolDriver : IProtocolDriver
    {
        // Browsing generates properties for status, measured and setpoint values only, as
        // configuration, description and control-block attributes would swamp the Thing Description.
        private static readonly FunctionalConstraint[] _browsedFunctionalConstraints = [FunctionalConstraint.ST, FunctionalConstraint.MX, FunctionalConstraint.SP];

        public string Scheme => IEC61850Endpoint.Scheme;

        public string WoTBindingUri => "https://www.w3.org/2019/wot/iec61850";

        public Task<IReadOnlyList<string>> DiscoverAsync(CancellationToken cancellationToken = default)
        {
            // IEC61850 does not support discovery
            return Task.FromResult<IReadOnlyList<string>>(Array.Empty<string>());
        }

        // The IEC 61850 client library is synchronous, so the browse runs on the thread pool.
        public Task<ThingDescription> BrowseAndGenerateTDAsync(string assetName, string assetEndpoint, CancellationToken cancellationToken = default)
            => Task.Run(() => BrowseAndGenerateTD(assetName, assetEndpoint, cancellationToken), cancellationToken);

        /// <summary>Reads the vendor name, model name and revision of the server with the MMS Identify service.</summary>
        public Task<AssetIdentity> GetAssetIdentityAsync(string assetEndpoint, CancellationToken cancellationToken = default)
            => Task.Run(() => GetAssetIdentity(assetEndpoint), cancellationToken);

        private static AssetIdentity GetAssetIdentity(string assetEndpoint)
        {
            if (!IEC61850Endpoint.TryParse(assetEndpoint, out string host, out int port))
            {
                throw new ArgumentException($"Expected an IEC 61850 server address in the format iec61850://host[:port], not '{assetEndpoint}'.", nameof(assetEndpoint));
            }

            IedConnection client = IEC61850NativeLibrary.CreateConnection();
            try
            {
                client.Connect(host, port);
                MmsServerIdentity identity = client.GetMmsConnection().GetServerIdentity();
                return AssetIdentity.Create(identity.vendorName, identity.modelName, identity.revision);
            }
            finally
            {
                try
                {
                    client.Abort();
                }
                catch (IedConnectionException)
                {
                    // never connected or already closed
                }

                client.Dispose();
            }
        }

        private static ThingDescription BrowseAndGenerateTD(string assetName, string assetEndpoint, CancellationToken cancellationToken)
        {
            if (!IEC61850Endpoint.TryParse(assetEndpoint, out string host, out int port))
            {
                throw new ArgumentException($"Expected an IEC 61850 server address in the format iec61850://host[:port], not '{assetEndpoint}'.", nameof(assetEndpoint));
            }

            ThingDescription td = new()
            {
                Context = ["https://www.w3.org/2022/wot/td/v1.1"],
                Id = ThingDescriptionId.FromAssetName(assetName),
                SecurityDefinitions = new() { NosecSc = new NosecSc() { Scheme = "nosec" } },
                Security = ["nosec_sc"],
                Type = ["Thing"],
                Name = assetName,
                Base = IEC61850Endpoint.ToUri(host, port),
                Title = assetName,
                Properties = new Dictionary<string, Property>(),
                Actions = new Dictionary<string, TDAction>()
            };

            IedConnection client = IEC61850NativeLibrary.CreateConnection();
            try
            {
                client.Connect(host, port);

                Log.Logger.Information("Connected to IEC 61850 server {Host}:{Port}", host, port);

                MmsServerIdentity identity = client.GetMmsConnection().GetServerIdentity();
                Log.Logger.Information("IEC 61850 server identity: vendor {Vendor}, model {Model}, revision {Revision}", identity.vendorName, identity.modelName, identity.revision);

                foreach (string ldName in client.GetServerDirectory(false))
                {
                    foreach (string lnName in client.GetLogicalDeviceDirectory(ldName))
                    {
                        string lnReference = ldName + "/" + lnName;

                        foreach (string dataObject in client.GetLogicalNodeDirectory(lnReference, ACSIClass.ACSI_CLASS_DATA_OBJECT))
                        {
                            cancellationToken.ThrowIfCancellationRequested();

                            string doReference = lnReference + "." + dataObject;

                            foreach (string element in client.GetDataDirectoryFC(doReference))
                            {
                                FunctionalConstraint fc = ObjectReference.getFC(element);
                                if (Array.IndexOf(_browsedFunctionalConstraints, fc) < 0)
                                {
                                    continue;
                                }

                                string daReference = doReference + "." + ObjectReference.getElementName(element);
                                MmsVariableSpecification specification = client.GetVariableSpecification(daReference, fc);
                                AddProperties(td.Properties, daReference, fc, specification);
                            }
                        }
                    }
                }

                Log.Logger.Information("Generated {Count} properties for IEC 61850 server {Host}:{Port}", td.Properties.Count, host, port);
            }
            catch (IedConnectionException ex)
            {
                Log.Logger.Warning(ex, "Could not browse IEC 61850 server {Host}:{Port}", host, port);
            }
            finally
            {
                try
                {
                    client.Abort();
                }
                catch (IedConnectionException)
                {
                    // never connected or already closed
                }

                client.Dispose();
            }

            return td;
        }

        private static void AddProperties(Dictionary<string, Property> properties, string reference, FunctionalConstraint fc, MmsVariableSpecification specification)
        {
            MmsType type = specification.GetType();

            if (type == MmsType.MMS_STRUCTURE)
            {
                foreach (MmsVariableSpecification child in specification)
                {
                    AddProperties(properties, reference + "." + child.GetName(), fc, child);
                }

                return;
            }

            if (!TryMapType(type, specification.Size(), out TypeEnum propertyType, out TypeString formType))
            {
                return;
            }

            properties.TryAdd(CreatePropertyName(reference, fc), CreateProperty(new IEC61850Address(reference, fc), propertyType, formType));
        }

        /// <summary>The property name for a data attribute: the object reference with '/' and '.' replaced, plus the FC.</summary>
        public static string CreatePropertyName(string reference, FunctionalConstraint fc)
        {
            ArgumentNullException.ThrowIfNull(reference);

            return reference.Replace('/', '_').Replace('.', '_') + "_" + fc;
        }

        public static Property CreateProperty(IEC61850Address address, TypeEnum propertyType, TypeString formType)
        {
            // status and measured values are read-only in IEC 61850
            bool readOnly = address.FunctionalConstraint != FunctionalConstraint.SP;

            GenericForm form = new()
            {
                Href = address.ToHref(),
                Op = readOnly ? [Op.Readproperty, Op.Observeproperty] : [Op.Readproperty, Op.Observeproperty, Op.Writeproperty],
                Type = formType,
                PollingTime = 1000
            };

            return new Property()
            {
                Type = propertyType,
                ReadOnly = readOnly,
                Observable = true,
                Forms = [form]
            };
        }

        /// <summary>Maps an MMS basic type and its size in bits to WoT property and form types.</summary>
        public static bool TryMapType(MmsType type, int size, out TypeEnum propertyType, out TypeString formType)
        {
            switch (type)
            {
                case MmsType.MMS_BOOLEAN:
                    propertyType = TypeEnum.Boolean;
                    formType = TypeString.Boolean;
                    return true;

                case MmsType.MMS_INTEGER:
                    propertyType = TypeEnum.Integer;
                    formType = size > 32 ? TypeString.Long : TypeString.Integer;
                    return true;

                case MmsType.MMS_UNSIGNED:
                    propertyType = TypeEnum.Integer;
                    formType = size > 16 ? TypeString.Long : TypeString.UnsignedShort;
                    return true;

                case MmsType.MMS_BIT_STRING:
                    propertyType = TypeEnum.Integer;
                    formType = TypeString.Long;
                    return true;

                case MmsType.MMS_FLOAT:
                    propertyType = TypeEnum.Number;
                    formType = size > 32 ? TypeString.Double : TypeString.Float;
                    return true;

                case MmsType.MMS_VISIBLE_STRING:
                case MmsType.MMS_STRING:
                    propertyType = TypeEnum.String;
                    formType = TypeString.String;
                    return true;

                case MmsType.MMS_UTC_TIME:
                    propertyType = TypeEnum.String;
                    formType = TypeString.DateTime;
                    return true;

                default:
                    propertyType = default;
                    formType = default;
                    return false;
            }
        }

        public async Task<AssetConnection> CreateAndConnectAssetAsync(ThingDescription td, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(td);

            if (!IEC61850Endpoint.TryParse(td.Base, out string host, out int port) || !td.Base.Contains("://", StringComparison.Ordinal))
            {
                throw new ArgumentException($"Expected an IEC 61850 server address in the format iec61850://host[:port], not '{td.Base}'.", nameof(td));
            }

            IEC61850Asset asset = new();
            try
            {
                await asset.ConnectAsync(host, port, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                await asset.DisposeAsync().ConfigureAwait(false);
                throw;
            }

            return new AssetConnection(asset, 1);
        }

        public AssetTag CreateTag(
            ThingDescription td,
            object form,
            string assetId,
            byte unitId,
            string variableId,
            string mappedUAExpandedNodeId,
            string mappedUAFieldPath)
        {
            GenericForm iec61850Form = JsonConvert.DeserializeObject<GenericForm>(form.ToString());

            // reject malformed hrefs when the asset is created rather than on every read
            IEC61850Address address = IEC61850Address.Parse(iec61850Form.Href);

            return new AssetTag()
            {
                Name = variableId,
                Address = address.ToHref(),
                UnitID = unitId,
                Type = iec61850Form.Type.ToString(),
                PollingInterval = (int)iec61850Form.PollingTime,
                MappedUAExpandedNodeID = mappedUAExpandedNodeId,
                MappedUAFieldPath = mappedUAFieldPath
            };
        }
    }
}
