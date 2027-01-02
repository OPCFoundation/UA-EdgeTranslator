# UA Edge Translator

## CI, Code Quality and Build Status

[![CI](https://github.com/OPCFoundation/UA-EdgeTranslator/actions/workflows/ci.yml/badge.svg?branch=main)](https://github.com/OPCFoundation/UA-EdgeTranslator/actions/workflows/ci.yml)
[![Coverage (UA Edge Translator)](https://raw.githubusercontent.com/OPCFoundation/UA-EdgeTranslator/badges/coverage.svg)](https://github.com/OPCFoundation/UA-EdgeTranslator/actions/workflows/ci.yml)
[![CodeQL](https://github.com/OPCFoundation/UA-EdgeTranslator/actions/workflows/codeql.yml/badge.svg?branch=main)](https://github.com/OPCFoundation/UA-EdgeTranslator/actions/workflows/codeql.yml)
[![Docker (UA Edge Translator)](https://github.com/OPCFoundation/UA-EdgeTranslator/actions/workflows/docker-publish.yml/badge.svg?branch=main)](https://github.com/OPCFoundation/UA-EdgeTranslator/actions/workflows/docker-publish.yml)
[![Docker (WoT Mapper)](https://github.com/OPCFoundation/UA-EdgeTranslator/actions/workflows/docker-publish-wotmapper.yml/badge.svg)](https://github.com/OPCFoundation/UA-EdgeTranslator/actions/workflows/docker-publish-wotmapper.yml)
[![Docker (Driver Pack)](https://github.com/OPCFoundation/UA-EdgeTranslator/actions/workflows/driver-pack.yml/badge.svg?branch=main)](https://github.com/OPCFoundation/UA-EdgeTranslator/actions/workflows/driver-pack.yml)
[![Helm Chart](https://github.com/OPCFoundation/UA-EdgeTranslator/actions/workflows/helm-publish.yml/badge.svg)](https://github.com/OPCFoundation/UA-EdgeTranslator/actions/workflows/helm-publish.yml)

> **What the coverage badge measures:** the UA Edge Translator **server** assembly and the **protocol drivers** (all drivers except the Windows-only OPC DA, AE and HDA drivers, which the cross-platform tests do not load). Vendored third-party libraries compiled into some drivers (the LoRaWAN network server, Matter controller, libiec61850 C# bindings and OCPP central system) are excluded from the percentage. See [coverage.runsettings](coverage.runsettings).

## Table of Contents

- [CI, Code Quality and Build Status](#ci-code-quality-and-build-status)
- [Introduction](#introduction)
- [How It Works](#how-it-works)
- [Star History](#star-history)
- [Supported Southbound Asset Interfaces (Protocol Drivers)](#supported-southbound-asset-interfaces-protocol-drivers)
- [Installation](#installation)
- [Installing on Windows (MSI)](#installing-on-windows-msi)
- [Running UA Edge Translator from a Docker environment](#running-ua-edge-translator-from-a-docker-environment)
  - [Using WSL containers instead of Docker Desktop on Windows](#using-wsl-containers-instead-of-docker-desktop-on-windows)
- [Running UA Edge Translator from a Kubernetes environment](#running-ua-edge-translator-from-a-kubernetes-environment)
  - [Kubernetes manifest file](#kubernetes-manifest-file)
- [Running UA Edge Translator from Azure IoT Edge/Hub](#running-ua-edge-translator-from-azure-iot-edgehub)
  - [Prerequisites](#prerequisites)
  - [Deploy with the Azure CLI](#deploy-with-the-azure-cli)
  - [Deploy from the Azure portal](#deploy-from-the-azure-portal)
  - [Persistent storage on the IoT Edge host](#persistent-storage-on-the-iot-edge-host)
  - [Configuring OPC Publisher](#configuring-opc-publisher)
  - [Notes](#notes)
- [Mandatory Environment Variables](#mandatory-environment-variables)
- [Optional Environment Variables](#optional-environment-variables)
- [WoT Connectivity 1.1 registry (preview)](#wot-connectivity-11-registry-preview)
- [Provisioning](#provisioning)
  - [Understanding provisioning mode, `IGNORE_PROVISIONING_MODE` and client-certificate trust](#understanding-provisioning-mode-ignore_provisioning_mode-and-client-certificate-trust)
- [Operation](#operation)
  - [Asset name rules](#asset-name-rules)
  - [Property descriptions](#property-descriptions)
  - [OPC UA data types of properties](#opc-ua-data-types-of-properties)
- [Publishing and Control over MQTT, Kafka and NATS](#publishing-and-control-over-mqtt-kafka-and-nats)
  - [Brokers and topics](#brokers-and-topics)
  - [Publishing asset data](#publishing-asset-data)
  - [Format of published messages](#format-of-published-messages)
  - [Diagnostics messages](#diagnostics-messages)
  - [Store and forward](#store-and-forward)
  - [Controlling assets](#controlling-assets)
    - [Action requests](#action-requests)
    - [Action responses](#action-responses)
    - [Commands that control publishing](#commands-that-control-publishing)
- [Web UI](#web-ui)
  - [Overview](#overview)
  - [OPC UA Settings](#opc-ua-settings)
  - [Address Space](#address-space)
  - [Assets](#assets)
  - [Protocol Drivers](#protocol-drivers)
  - [WoT Files](#wot-files)
  - [Publishing](#publishing)
  - [Control](#control)
  - [OPC UA Mappings](#opc-ua-mappings)
    - [How "Suggest mapping" works](#how-suggest-mapping-works)
    - [Configuring GitHub Copilot for Suggest mapping](#configuring-github-copilot-for-suggest-mapping)
  - [Certificates](#certificates)
  - [Settings](#settings)
- [Protocol Driver Implementation Specifics](#protocol-driver-implementation-specifics)
  - [Trusting OCPP charge points](#trusting-ocpp-charge-points)
  - [Trusting LoRaWAN gateways](#trusting-lorawan-gateways)
- [How to build your own Protocol Driver](#how-to-build-your-own-protocol-driver)
  - [Optional asset and driver interfaces](#optional-asset-and-driver-interfaces)
    - [IBatchAsset](#ibatchasset)
    - [IObservableAsset](#iobservableasset)
    - [IEventingAsset](#ieventingasset)
    - [IConditionAsset](#iconditionasset)
    - [IHistoricalAsset](#ihistoricalasset)
    - [Driver-level extensions](#driver-level-extensions)
    - [Concurrency](#concurrency)
  - [Asynchronous driver interfaces (breaking change)](#asynchronous-driver-interfaces-breaking-change)
  - [Publishing the protocol drivers locally](#publishing-the-protocol-drivers-locally)
- [Protocol driver allow-list (trust manifest)](#protocol-driver-allow-list-trust-manifest)
  - [Trust model](#trust-model)
  - [Behavior](#behavior)
  - [Configuration](#configuration)
  - [Manifest format](#manifest-format)
  - [Generating the manifest](#generating-the-manifest)
  - [Verifying enforcement](#verifying-enforcement)
- [Software Bill of Materials (SBOM)](#software-bill-of-materials-sbom)
  - [Verifying the SBOM of a container image](#verifying-the-sbom-of-a-container-image)
  - [Verifying the SBOM of an MSI](#verifying-the-sbom-of-an-msi)
  - [Generating a dependency SBOM locally](#generating-a-dependency-sbom-locally)
- [Generating WoT Thing Descriptions from PLC Engineering Tools](#generating-wot-thing-descriptions-from-plc-engineering-tools)
  - [Building the UA-WoTGenerator Tool](#building-the-ua-wotgenerator-tool)
  - [Beckhoff (TwinCAT) — exporting a `.tmc` file](#beckhoff-twincat--exporting-a-tmc-file)
  - [Rockwell (Studio 5000 / RSLogix 5000) — exporting a tag CSV file](#rockwell-studio-5000--rslogix-5000--exporting-a-tag-csv-file)
  - [Mitsubishi (GX Works3) — exporting the global labels](#mitsubishi-gx-works3--exporting-the-global-labels)
  - [Schneider Electric (EcoStruxure Control Expert / Machine Expert / Machine Expert - Basic) — exporting the variables](#schneider-electric-ecostruxure-control-expert--machine-expert--machine-expert---basic--exporting-the-variables)
  - [Siemens (TIA Portal V15.1..V21) — using the project file directly](#siemens-tia-portal-v151v21--using-the-project-file-directly)
    - [Prerequisites (on the machine that runs the UA-WoTGenerator tool)](#prerequisites-on-the-machine-that-runs-the-ua-wotgenerator-tool)
    - [Build configuration](#build-configuration)
    - [Password-protected projects (TIA Project User Management)](#password-protected-projects-tia-project-user-management)
      - [Option 1 (recommended when you don't want to script credentials): attach to a running TIA Portal session](#option-1-recommended-when-you-dont-want-to-script-credentials-attach-to-a-running-tia-portal-session)
      - [Option 2: open headlessly with credentials from environment variables](#option-2-open-headlessly-with-credentials-from-environment-variables)
    - [Running the UA-WoTGenerator tool](#running-the-ua-wotgenerator-tool)
- [Generating a Thing Description for a Fixed-Function Asset](#generating-a-thing-description-for-a-fixed-function-asset)
  - [Option A (preferred): get the Thing Description directly from the vendor](#option-a-preferred-get-the-thing-description-directly-from-the-vendor)
  - [Option B: generate the Thing Description from the user manual using an LLM](#option-b-generate-the-thing-description-from-the-user-manual-using-an-llm)
- [UA WoT Mapper](#ua-wot-mapper)
  - [Mapping WoT Properties to OPC UA Information Model Types](#mapping-wot-properties-to-opc-ua-information-model-types)
  - [How to use the UA WoT Mapper](#how-to-use-the-ua-wot-mapper)
  - [Configuring the UA Cloud Library connection](#configuring-the-ua-cloud-library-connection)
    - [Persisting generated Thing Descriptions](#persisting-generated-thing-descriptions)
  - [Building and running UA-WoTMapper](#building-and-running-ua-wotmapper)
- [Threat Model and Security Considerations](#threat-model-and-security-considerations)
  - [STRIDE Analysis of OPC UA server interface](#stride-analysis-of-opc-ua-server-interface)
  - [STRIDE Analysis of the Diagnostics Dashboard (Web UI)](#stride-analysis-of-the-diagnostics-dashboard-web-ui)
  - [STRIDE Analysis of LoRaWAN and OCPP Secure WebSocket server interfaces](#stride-analysis-of-lorawan-and-ocpp-secure-websocket-server-interfaces)
  - [STRIDE Analysis of the MQTT, Kafka and NATS broker interfaces](#stride-analysis-of-the-mqtt-kafka-and-nats-broker-interfaces)

## Introduction

Onboard and project any industrial asset to OPC UA in seconds! UA Edge Translator is a standards-based and containerized industrial connectivity edge application translating from many proprietary protocols to [OPC UA](https://opcfoundation.org/) leveraging the [W3C Web of Things (WoT)](https://www.w3.org/WoT/) thing descriptions via the [WoT-Connectivity specification](https://reference.opcfoundation.org/WoT/v100/docs/), version 1.02. Data transformation into OPC UA [Companion Specs](https://opcfoundation.org/about/opc-technologies/opc-ua/ua-companion-specifications/) is also supported. Thing Descriptions and their mappings into OPC UA Companion Specs can be generated fully automatically using GitHub Copilot directly within the UI. The data of the assets can also be [published to MQTT, Kafka and NATS brokers](#publishing-and-control-over-mqtt-kafka-and-nats) as OPC UA PubSub messages, and commands received from these brokers can be executed on the assets. UA Edge Translator runs on both ARM and X64 architectures, it runs on both Windows and Linux and it runs in both Docker and Kubernetes environments.

## How It Works

UA Edge Translator solves the common "brownfield" use case of connecting disparate industrial assets with many different interfaces and translating their data into an OPC UA information model (ideally to one of the [standardized companion specifications](https://opcfoundation.org/developer-tools/documents/) from the [UA Cloud Library](https://uacloudlibrary.opcfoundation.org/)), enabling processing of the assets' data either on the edge or in the cloud leveraging a normalized, IEC standard (OPC UA) data format. This accelerates Industrial IoT projects and saves cost since the data doesn't need to be normalized in the cloud and makes use of the OT expertise often only found on-premises. For defining a mapping from the proprietary data format to OPC UA, the Web of Things (WoT) Thing Description schema (JSON-LD-based) is used. Additionally, the mechanism to provide the schema to the UA Edge Translator is also leveraging OPC UA. Therefore, for the first time, OPC UA is used for both the control and data plane for industrial connectivity, while previous solutions only used OPC UA for the data plane and a proprietary REST interface for the control plane.

## Star History

<a href="https://www.star-history.com/?repos=OPCFoundation%2FUA-EdgeTranslator&type=date&legend=top-left">
 <picture>
   <source media="(prefers-color-scheme: dark)" srcset="https://api.star-history.com/chart?repos=OPCFoundation/UA-EdgeTranslator&type=date&theme=dark&legend=top-left&sealed_token=i9LpD90-foEgyzYnbV43h33tLhc4YMyrT5zaOS1RaW324gV5NDwdzHjC1gRL_0HKRUbMZT52y2EgpOoiMhfaxFnLm406LAqdf_jBEFC2PG7-RQxuaiITzw" />
   <source media="(prefers-color-scheme: light)" srcset="https://api.star-history.com/chart?repos=OPCFoundation/UA-EdgeTranslator&type=date&legend=top-left&sealed_token=i9LpD90-foEgyzYnbV43h33tLhc4YMyrT5zaOS1RaW324gV5NDwdzHjC1gRL_0HKRUbMZT52y2EgpOoiMhfaxFnLm406LAqdf_jBEFC2PG7-RQxuaiITzw" />
   <img alt="Star History Chart" src="https://api.star-history.com/chart?repos=OPCFoundation/UA-EdgeTranslator&type=date&legend=top-left&sealed_token=i9LpD90-foEgyzYnbV43h33tLhc4YMyrT5zaOS1RaW324gV5NDwdzHjC1gRL_0HKRUbMZT52y2EgpOoiMhfaxFnLm406LAqdf_jBEFC2PG7-RQxuaiITzw" />
 </picture>
</a>

## Supported Southbound Asset Interfaces (Protocol Drivers)

The following southbound asset interfaces (a.k.a. protocol drivers) are supported:

1. Modbus TCP
1. Modbus RTU
1. OPC UA
1. OPC DA (a.k.a. OPC Classic Data Access)
1. OPC A&E (a.k.a. OPC Classic Alarms & Events)
1. OPC HDA (a.k.a. OPC Classic Historical Data Access)
1. HTTP
1. Siemens S7 Comm
1. Rockwell CIP (EtherNet/IP)
1. Beckhoff ADS (TwinCAT)
1. LoRaWAN
1. Matter
1. OCPP (Open Charge Point Protocol) V1.6J
1. OCPP (Open Charge Point Protocol) V2.1 (experimental)
1. Mitsubishi MC Protocol
1. KNX
1. Aveva PI (experimental)
1. BACnet
1. IEC61850 (experimental)
1. DMTF Redfish (experimental)
1. SNMPv3 (experimental)

Other southbound asset interfaces can easily be added by implementing the IAsset interface (for runtime interaction with the asset) as well as the IProtocolDriver interface (for asset onboarding). 

There is also a tool provided (UA-WoTGenerator) that can convert from an OPC UA nodeset file (with instance variable nodes defined in it), an AutomationML file, a Beckhoff TwinCAT module class file, a Rockwell Studio 5000 tag CSV export, a Mitsubishi GX Works3 global label export, a Schneider Electric EcoStruxure Control Expert, Machine Expert or Machine Expert - Basic export, an Asset Admin Shell file, or a Siemens TIA Portal project file (via TIA Openness) to a WoT Thing Model file. See [Generating WoT Thing Descriptions from PLC Engineering Tools](#generating-wot-thing-descriptions-from-plc-engineering-tools) below for details.

Additionally, a browser-based tool (UA-WoTMapper) is provided that lets you interactively map the properties of a WoT Thing Model onto the types of an OPC UA information model via drag & drop. See [UA WoT Mapper](#ua-wot-mapper) below for details. The same mapping is built into the translator's dashboard as the [OPC UA Mappings](#opc-ua-mappings) page, which maps onto the running server's types and applies the result directly.

## Installation

UA Edge Translator is available as a pre-built Docker container (supporting both AMD64 and ARM64 CPUs) directly from GitHub and will run on any Docker- or Kubernetes-enabled edge device. See "Packages" in this repo for details. To run it natively on Windows instead, install it as a Windows service with the Windows MSI installer, which includes all protocol drivers; see [Installing on Windows (MSI)](#installing-on-windows-msi).

## Installing on Windows (MSI)

As an alternative to the container images, UA Edge Translator can run natively on Windows (Windows 10/Windows Server 2016 or later) as a Windows service. The Windows MSI installers are built by the [Docker (Driver Pack)](.github/workflows/driver-pack.yml) workflow next to the driver-pack image and are hosted on GitHub:

* **Releases**: every `v*` release has the MSIs attached, see [Releases](https://github.com/OPCFoundation/UA-EdgeTranslator/releases).
* **Latest main build**: the pre-release [windows-installer-latest](https://github.com/OPCFoundation/UA-EdgeTranslator/releases/tag/windows-installer-latest) is replaced by every build of `main`.

Each build also has a [build provenance attestation](https://docs.github.com/actions/security-for-github-actions/using-artifact-attestations), which can be checked with `gh attestation verify UAEdgeTranslator-<version>-x64.msi --repo OPCFoundation/UA-EdgeTranslator`, and a CycloneDX SBOM (`UAEdgeTranslator-<version>-<platform>.cdx.json`, attached next to the MSI), see [Software Bill of Materials (SBOM)](#software-bill-of-materials-sbom).

There are two MSIs, which install the same service, so installing one replaces the other:

| MSI | Use it for |
|---|---|
| `UAEdgeTranslator-<version>-x64.msi` | 64-bit Windows. Includes every protocol driver of the driver pack except OPC DA, OPC A&E and OPC HDA. |
| `UAEdgeTranslator-<version>-x86.msi` | The OPC Classic (OPC DA, A&E and HDA) drivers, which are 32-bit COM clients and only load in the 32-bit server. Includes all other drivers as well. Runs as a 32-bit process on 64-bit Windows too. |

A process can only load binaries of its own architecture: the 64-bit server cannot load the 32-bit OPC Classic drivers (or the 32-bit COM components they use), which is why they are only in the x86 MSI. All other drivers are built as AnyCPU and load in either server; the MSI build checks every binary of the package and fails if one cannot be loaded by the packaged server.

The MSI installs the self-contained server (no .NET runtime needs to be installed) to `C:\Program Files\OPC Foundation\UA Edge Translator` (`C:\Program Files (x86)\...` for the x86 MSI). The drivers are installed automatically along with the translator: the MSI ships the drivers of the driver pack in `drivers\<name>`, together with the driver pack's signed [allow-list](#protocol-driver-allow-list-trust-manifest) (`drivers\drivers.allowlist.json` and `drivers.allowlist.sigstore.json`), so only the signed driver binaries are loaded. Like in the container, verifying the allow-list signature needs access to the Sigstore services; for air-gapped machines see `DRIVER_ALLOWLIST_OFFLINE_MODE`. The MSI registers the Windows service `UAEdgeTranslator` (display name "UA Edge Translator", automatic start, running as LocalSystem and restarted after a failure), a Start menu shortcut to the [diagnostics dashboard](#web-ui) on http://localhost:8081 and, unless disabled, a Windows Firewall rule for OPC UA (TCP port 4840).

The installer UI asks for the OPC UA username and password (see [Mandatory Environment Variables](#mandatory-environment-variables)), the application name and whether to add the firewall rule. The username and password are required: the installation does not continue without both, and an unattended installation without them fails (exit code 1603) before anything is installed. For an unattended installation pass them as properties:

```
msiexec /i UAEdgeTranslator-<version>-x64.msi /qn OPCUA_USERNAME=admin OPCUA_PASSWORD=<password> APP_NAME=MyEdgeTranslator FIREWALL=0
```

| Property | Description |
|---|---|
| `OPCUA_USERNAME`, `OPCUA_PASSWORD` | Required. Credentials OPC UA clients and the dashboard log in with; the service is started at the end of the installation. They are kept on upgrade and repair, so an upgrade may leave both empty to keep the stored credentials (switching between the x64 and the x86 MSI needs them again, as the two use different registry views). |
| `APP_NAME` | Optional OPC UA application name (default `UAEdgeTranslator`). Kept on upgrade. |
| `FIREWALL` | `1` (default) adds the inbound firewall rule for TCP port 4840; pass `FIREWALL=0` to leave the firewall unchanged. |
| `INSTALLFOLDER` | Installation folder. |

The service has no container environment, so it reads its [environment variables](#optional-environment-variables) from the registry key `HKEY_LOCAL_MACHINE\SOFTWARE\OPC Foundation\UA Edge Translator\Environment` (`HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\OPC Foundation\UA Edge Translator\Environment` for the x86 MSI): every string value of the key is set as the environment variable of the same name, overriding the system environment. The installer writes `OPCUA_USERNAME`, `OPCUA_PASSWORD` and `APP_NAME` there; add further variables (for example `UACLURL` or `ADS_SOURCE_AMS_NET_ID`) as string values and restart the service. Only SYSTEM and Administrators can read the key. As with containers, settings saved on the dashboard's Settings page override these values.

The service uses the installation folder as its working directory, so its data lives in `pki`, `settings`, `nodesets` and `logs` below it, the same folders the container uses in `/app`. The installer restricts these folders to SYSTEM and Administrators, as `pki` holds the private key of the application certificate. Manage the service with `services.msc` or PowerShell, for example `Restart-Service UAEdgeTranslator`; the service log is written to `logs\ua-edgetranslator-<date>.log`.

An upgrade (installing a newer MSI) keeps the configuration, the certificates, the Thing Descriptions and the logs, but replaces the installed files, including `Ua.Edge.Translator.Config.xml`. An uninstall removes the program files, the service, the shortcut and the firewall rule, but keeps the data folders and the `Environment` registry key; delete them manually for a complete removal.

> **Note**: The MSIs contain the Windows build of the Matter driver (target framework `net11.0-windows10.0.26100.0`), which commissions Matter devices over the Windows Bluetooth LE stack instead of BlueZ, so the machine needs a Bluetooth LE adapter for commissioning. The LoRaWAN Network Server (ports 5000/5001) and the OCPP Central System (ports 19520/19521) listen on the host directly; open them in the Windows Firewall if gateways or charge points connect from other machines.

> **Note**: A verbose MSI log (`msiexec /l*v`) can contain the values written to the registry, including `OPCUA_PASSWORD`. Protect or delete such logs.

To build the MSIs yourself, install the [.NET SDK](https://dotnet.microsoft.com/download) and run `Installer\build-msi.ps1 -Platform x64` (or `-Platform x86`) on Windows. Without `-DriversDir` the script publishes the drivers from source, unsigned and therefore without allow-list enforcement; with `-DriversDir` it packages a downloaded driver pack (the `driverpack-*`, `msidriver-*` and `drivers-allowlist` artifacts of the Docker (Driver Pack) workflow; `msidriver-<name>` is the Windows build of a driver, currently Matter, which is covered by the signed allow-list but not part of the Linux driver pack image, and replaces `driverpack-<name>` in the MSI). The MSI is written to `Installer\bin`. The installer is built with the [WiX Toolset](https://wixtoolset.org/) v6, which is subject to the [WiX Open Source Maintenance Fee](https://wixtoolset.org/osmf/).

## Running UA Edge Translator from a Docker environment

```
# 1) Create a named volume for drivers
docker volume create translator_drivers

# 2) Copy drivers from the driver-pack image into the volume
docker run --rm \
  -v translator_drivers:/out \
  ghcr.io/opcfoundation/ua-edgetranslator-drivers:main \
  /bin/sh -c 'cp -a /drivers/. /out/'

# 3) Create a persistent settings directory
sudo mkdir -p /uaedgetranslator/settings

# 4) Determine the UID and GID used by the container
docker run --rm --entrypoint id ghcr.io/opcfoundation/ua-edgetranslator:main

# 5) Set ownership of the settings directory
sudo chown -R <UID>:<GID> /uaedgetranslator/settings

# 6) Run UA Edge Translator
docker run -itd \
  --name ua-edge-translator \
  --restart unless-stopped \
  -v translator_drivers:/app/drivers \
  -v /uaedgetranslator/settings:/app/settings \
  -e OPCUA_USERNAME="REPLACE_ME" \
  -e OPCUA_PASSWORD="REPLACE_ME" \
  -p 4840:4840 \
  -p 8081:8081 \
  ghcr.io/opcfoundation/ua-edgetranslator:main
```

> **Note**: UA Edge Translator writes runtime configuration data to /app/settings. When using a bind mount for this directory, the host directory must be writable by the user running UA Edge Translator inside the container. The bind mount also preserves the settings when the container is removed or recreated.

In addition, the following folders within the Docker container store certificates, secrets and settings and should be mapped and persisted (-v argument in Docker command line) to the Docker host to encrypted folders, e.g. protected folders using BitLocker:
* `/app/logs` (log files)
* `/app/pki` (certificates and keys)
* `/app/nodesets` (OPC UA nodesets for referenced companion specifications)
* `/app/drivers` (protocol driver DLLs, see above)

E.g. -v c:/uaedgetranslator/pki:/app/pki, etc.

Client certificates need to be manually moved from the /pki/rejected/certs folder to the /pki/trusted/certs folder to trust an OPC UA client trying to connect.

### Using WSL containers instead of Docker Desktop on Windows

On Windows, the WSL container CLI (`wslc`, included in WSL 2.9.3 and later; update with `wsl --update`) runs and builds the container images without Docker Desktop:

```powershell
wslc volume create translator_drivers
wslc run --rm -v translator_drivers:/out ghcr.io/opcfoundation/ua-edgetranslator-drivers:main /bin/sh -c 'cp -a /drivers/. /out/'
wslc run -itd --name ua-edge-translator --restart unless-stopped `
  -v translator_drivers:/app/drivers `
  -v C:/uaedgetranslator/settings:/app/settings `
  -e OPCUA_USERNAME="REPLACE_ME" -e OPCUA_PASSWORD="REPLACE_ME" `
  -p 0.0.0.0:4840:4840 -p 0.0.0.0:8081:8081 `
  ghcr.io/opcfoundation/ua-edgetranslator:main
```

The commands and options used in this document are the same as for `docker`, with these differences:

* `wslc` publishes ports on `127.0.0.1` only. Put `0.0.0.0:` in front of a port that other machines must reach, such as OPC UA clients, or assets that connect to UA Edge Translator (OCPP chargers, LoRaWAN gateways). Windows Firewall may also have to allow the port.
* Images, containers and volumes are not shared with Docker Desktop. Copy an image with `docker save -o image.tar <image>` and `wslc load -i image.tar`.
* `wslc` has no `--privileged`, `--device` and `--platform` options and no `compose` and `buildx` commands. Run drivers that need a device of the host with Docker on Linux, or natively on Windows (see [Installing on Windows (MSI)](#installing-on-windows-msi)).

To use `wslc` for the **Docker** launch profiles in Visual Studio 2026 (18.13 or later), select it in **Tools > Options > Container Tools > Container Runtime**. With **Auto**, Visual Studio uses Docker as long as it is installed. A `ContainerRuntimeCommand` property in `UAServer/UAEdgeTranslator.csproj.user` takes precedence over this option, so remove it or set it to `wslc`. If Docker Desktop still runs the debug container, stop it first with `docker stop UAEdgeTranslator`, because both use the same ports.

## Running UA Edge Translator from a Kubernetes environment

The recommended way to deploy UA Edge Translator on Kubernetes is the official Helm chart under [deploy/helm/ua-edgetranslator](deploy/helm/ua-edgetranslator/). It renders the same resource set as the manifest below, but parameterizes the namespace, images, credentials, persistence, service exposure, security context, driver-pack rollout, RBAC and NetworkPolicy — so non-trivial deployments no longer need to fork the manifest. By default it uses a `ClusterIP` service exposing only the OPC UA port and `PersistentVolumeClaim` persistence.

Provision the OPC UA credentials `Secret` out-of-band, then install the chart from the OCI registry:

```
kubectl create namespace ua-edgetranslator
kubectl -n ua-edgetranslator create secret generic ua-edgetranslator-credentials \
    --from-literal=OPCUA_USERNAME='<username>' \
    --from-literal=OPCUA_PASSWORD='<password>'

helm install ua-edgetranslator \
    oci://ghcr.io/opcfoundation/charts/ua-edgetranslator \
    --namespace ua-edgetranslator \
    --set credentials.existingSecret=ua-edgetranslator-credentials
```

See the [chart README](deploy/helm/ua-edgetranslator/README.md) for provisioning the credentials `Secret`, pinning driver-pack allow-list `ConfigMap`s, RBAC, persistence options, the full values reference, and a migration guide from the manifest.

### Kubernetes manifest file

A single-file Kubernetes manifest is also provided: [UA-EdgeTranslator.yaml](UA-EdgeTranslator.yaml). It creates a dedicated `ua-edgetranslator-namespace`, deploys UA Edge Translator with an init container that copies the protocol drivers from the driver-pack image into a shared volume, and exposes the OPC UA, LoRaWAN and OCPP ports via a `LoadBalancer` service.
Apply it to your cluster directly from this repository with:

```
kubectl apply -f https://raw.githubusercontent.com/OPCFoundation/UA-EdgeTranslator/main/UA-EdgeTranslator.yaml
```

Before applying, review the manifest and consider adjusting the following to suit your environment:
* The `OPCUA_USERNAME` and `OPCUA_PASSWORD` environment variables (consider using a Kubernetes `Secret` instead of inline values for production).
* The `hostPath` entries for the `settings`, `pki`, `logs` and `nodesets` volumes — these default to paths under `/mnt/c/K3s/UAEdgeTranslator/` (suitable for K3s on WSL) and should be changed to persistent locations on your nodes (or replaced with `PersistentVolumeClaims`).
* The exposed service ports if you do not need LoRaWAN (5000/5001) or OCPP (19520/19521).

## Running UA Edge Translator from Azure IoT Edge/Hub

UA Edge Translator can be deployed to an [Azure IoT Edge](https://learn.microsoft.com/azure/iot-edge/) device managed by an [Azure IoT Hub](https://learn.microsoft.com/azure/iot-hub/). A ready-to-use deployment manifest is provided in this repository: [deployment.template.json](deployment.template.json). It deploys:

* The standard Azure IoT Edge system modules (`$edgeAgent` and `$edgeHub`, both pinned to the 1.5 LTS tag).
* An `uaedgetranslatordrivers` module that runs once (`restartPolicy: never`) and copies the signed protocol drivers from the `ghcr.io/opcfoundation/ua-edgetranslator-drivers:main` image into a shared Docker named volume.
* The `uaedgetranslator` module itself, which mounts that shared drivers volume into `/app/drivers` and exposes the OPC UA (4840), LoRaWAN (5000/5001) and OCPP (19520/19521) ports on the host.
* The Microsoft [OPC Publisher](https://github.com/Azure/Industrial-IoT/blob/release/2.9.16/docs/opc-publisher/readme.md) module (`mcr.microsoft.com/iotedge/opc-publisher:2.9`), which connects to the OPC UA server exposed by UA Edge Translator at `opc.tcp://uaedgetranslator:4840` and forwards the translated OPC UA telemetry **to the local `$edgeHub` module** (not directly to IoT Hub). `$edgeHub` then routes it upstream via `FROM /messages/modules/opcpublisher/* INTO $upstream` and applies its [store-and-forward](https://learn.microsoft.com/azure/iot-edge/offline-capabilities) buffer (`timeToLiveSecs = 7200`) when the cloud link is down. The manifest does **not** set `--mqc` / `--ec` / any other external broker connection string, so the IoT Hub SDK `ModuleClient` inside OPC Publisher uses the auto-injected `EdgeHubConnectionString` and goes through `edgeHub`.

#### Prerequisites

* An [Azure IoT Hub](https://learn.microsoft.com/azure/iot-hub/iot-hub-create-through-portal) instance.
* An [IoT Edge device](https://learn.microsoft.com/azure/iot-edge/how-to-provision-single-device-linux-symmetric) registered with that IoT Hub and running the [Azure IoT Edge 1.5 LTS](https://learn.microsoft.com/azure/iot-edge/support) runtime on a Linux host (AMD64 or ARM64).
* The [Azure CLI](https://learn.microsoft.com/cli/azure/install-azure-cli) with the [`azure-iot` extension](https://learn.microsoft.com/cli/azure/iot) installed (`az extension add --name azure-iot`).

#### Deploy with the Azure CLI

1. Edit [deployment.template.json](deployment.template.json) and replace the `OPCUA_USERNAME` / `OPCUA_PASSWORD` placeholder values with the credentials you want OPC UA clients to use when connecting to UA Edge Translator. For production, store these in [Azure Key Vault](https://learn.microsoft.com/azure/key-vault/) or use the [IoT Edge secret injection pattern](https://learn.microsoft.com/azure/iot-edge/how-to-manage-device-secrets) instead of inlining them in the manifest.
2. Optionally add any of the [Optional Environment Variables](#optional-environment-variables) (for example `UACLURL`, `LICENSE_KEY` or `WOT_MAX_FILE_BYTES`) to the `env` block of the `uaedgetranslator` module.
3. Apply the deployment to your IoT Edge device:

```
az iot edge set-modules `
  --hub-name <your-iot-hub-name> `
  --device-id <your-iot-edge-device-id> `
  --content ./deployment.template.json
```

4. Verify on the IoT Edge device that all four modules are reported as `running` (note that `uaedgetranslatordrivers` will report as exited / stopped once it has copied the drivers — this is expected because its `restartPolicy` is `never`):

```
sudo iotedge list
```

#### Deploy from the Azure portal

You can also apply the manifest from the portal:

1. Navigate to your IoT Hub → **Devices** → select your IoT Edge device → **Set Modules**.
2. Choose **Review + create** → **Load from a JSON file** and pick [deployment.template.json](deployment.template.json).
3. Update the `OPCUA_USERNAME` / `OPCUA_PASSWORD` environment variables under the `uaedgetranslator` module before submitting.

#### Persistent storage on the IoT Edge host

The manifest creates Docker named volumes (`uaedgetranslator-drivers`, `uaedgetranslator-settings`, `uaedgetranslator-pki`, `uaedgetranslator-logs`, `uaedgetranslator-nodesets`, `opcpublisher-pn`, `opcpublisher-pki`, `opcpublisher-logs`) that survive container restarts and module updates. For production deployments, consider the following:

* Replace the named volumes with bind mounts to encrypted folders on the host (e.g. LUKS-encrypted partitions) by adjusting the `Mounts` entries in the `createOptions` field — the `/app/pki` folders (for both UA Edge Translator and OPC Publisher) in particular contain private keys and **must** be protected.
* Client certificates need to be manually moved from `/app/pki/rejected/certs` to `/app/pki/trusted/certs` inside the container (`docker exec` into the `uaedgetranslator` module) to trust an OPC UA client trying to connect. Because OPC Publisher acts as an OPC UA *client* against UA Edge Translator, its certificate from `opcpublisher-pki/own/certs` must also be copied into UA Edge Translator's trusted store before subscriptions can be established.

#### Configuring OPC Publisher

OPC Publisher reads its subscription configuration from `/app/pn/publishednodes.json`. Before applying the manifest, populate the `opcpublisher-pn` volume on the IoT Edge host with a `publishednodes.json` file describing which OPC UA nodes to subscribe to on UA Edge Translator. A minimal example:

```json
[
  {
    "EndpointUrl": "opc.tcp://uaedgetranslator:4840",
    "UseSecurity": true,
    "OpcAuthenticationMode": "UsernamePassword",
    "OpcAuthenticationUsername": "REPLACE_ME",
    "OpcAuthenticationPassword": "REPLACE_ME",
    "OpcNodes": [
      {
        "Id": "nsu=http://opcfoundation.org/UA/WoTCon/;s=YourAssetVariable",
        "OpcSamplingInterval": 1000,
        "OpcPublishingInterval": 1000
      }
    ]
  }
]
```

The `EndpointUrl` uses the module's hostname (`uaedgetranslator`) because all IoT Edge modules on the same device share a Docker bridge network and can resolve each other by module name. The credentials must match the `OPCUA_USERNAME` / `OPCUA_PASSWORD` configured for UA Edge Translator. See the [OPC Publisher configuration schema](https://github.com/Azure/Industrial-IoT/blob/release/2.9.16/docs/opc-publisher/readme.md#configuration-schema) and [`publishednodes.json` reference](https://github.com/Azure/Industrial-IoT/blob/release/2.9.16/docs/opc-publisher/readme.md#configuration-via-configuration-file) for the full schema.

To populate the volume, SSH to the IoT Edge device and run:

```
sudo docker volume create opcpublisher-pn
sudo cp publishednodes.json /var/lib/docker/volumes/opcpublisher-pn/_data/publishednodes.json
sudo chown 1000:1000 /var/lib/docker/volumes/opcpublisher-pn/_data/publishednodes.json
```

Alternatively, OPC Publisher exposes IoT Hub direct methods (`PublishNodes_V1`, `UnpublishNodes_V1`, `GetConfiguredNodesOnEndpoint_V1`, …) so the configuration can be managed from the cloud after the module starts. See the [OPC Publisher direct methods API reference](https://github.com/Azure/Industrial-IoT/blob/release/2.9.16/docs/opc-publisher/directmethods.md) and [command-line options reference](https://github.com/Azure/Industrial-IoT/blob/release/2.9.16/docs/opc-publisher/commandline.md).

#### Notes

* The `uaedgetranslatordrivers` module has `restartPolicy: never` and `startupOrder: 0` so it runs once at deployment time, copies the signed drivers into the shared volume, and then exits cleanly. The `uaedgetranslator` module starts afterward (`startupOrder: 1`) and consumes the drivers from the same volume. OPC Publisher starts last (`startupOrder: 2`) so the OPC UA endpoint is reachable when it tries to connect.
* Because the images on `ghcr.io/opcfoundation` and `mcr.microsoft.com` are public, no `registryCredentials` entry is required. If you mirror them into [Azure Container Registry](https://learn.microsoft.com/azure/container-registry/) or another private registry, add the credentials under `$edgeAgent → settings → registryCredentials`.
* The same caveats that apply to the Docker deployment apply here too — see the notes under [Protocol Driver Implementation Specifics](#protocol-driver-implementation-specifics) about BACnet, Matter, Rockwell discovery and Modbus RTU, which all require `--network=host` (which IoT Edge does not expose by default) or device pass-through. To enable host networking for those protocols, add `"NetworkMode": "host"` to the module's `createOptions.HostConfig`.
* The OPC Publisher command line in the manifest uses `--aa` (auto-accept untrusted certificates) for ease of first-time setup. **Remove `--aa` for production** and instead exchange certificates manually between OPC Publisher (`opcpublisher-pki`) and UA Edge Translator (`uaedgetranslator-pki`).
* The manifest sets `IGNORE_PROVISIONING_MODE=1` on the `uaedgetranslator` module because OPC Publisher does **not** support the OPC UA GDS Server Push provisioning mechanism, so it cannot inject an issuer certificate to take UA Edge Translator out of provisioning mode. Without this flag, OPC Publisher would be unable to browse or subscribe to the WoT-Connectivity-related OPC UA nodes. Note that with this flag set, OPC Publisher's client certificate is **not** auto-accepted (see [Provisioning mode, `IGNORE_PROVISIONING_MODE` and client-certificate trust](#understanding-provisioning-mode-ignore_provisioning_mode-and-client-certificate-trust)): on first connection it lands in the `uaedgetranslator-pki` `rejected/certs` store and must be trusted once — move it to `trusted/certs` (manually or with the **Trust** button on the [Certificates dashboard](#certificates)). **Remove `IGNORE_PROVISIONING_MODE` for production** if you have another way to provision UA Edge Translator (e.g. manually copying an issuer certificate into the `uaedgetranslator-pki` volume at `issuer/certs`).

## Mandatory Environment Variables

All environment variables of UA Edge Translator itself can also be viewed and changed on the dashboard's [Settings](#settings) page. Values saved there are persisted in `settings/translator-settings.json` and take precedence over the environment. Variables read by protocol drivers (for example `OPCUA_CLIENT_USERNAME`, `DISABLE_TLS` or `REDFISH_USERNAME`) are not shown there, as the drivers are independent of the translator; set them in the environment.

* `OPCUA_USERNAME` - OPC UA username to connect to UA Edge Translator. **The server refuses to start if this is missing or empty.**
* `OPCUA_PASSWORD` - OPC UA password to connect to UA Edge Translator. **The server refuses to start if this is missing or empty.**

## Optional Environment Variables

The variables for sending asset data to, and receiving commands from, message brokers (`PUBLISHING_*`, `CONTROL_ENABLED` and `PUBSUB_*`) are described in [Publishing and Control over MQTT, Kafka and NATS](#publishing-and-control-over-mqtt-kafka-and-nats). The `SIEMENS_TIA_*` variables belong to the separate UA-WoTGenerator tool and are described with its Siemens importer.

* `APP_NAME` - OPC UA application name to use. Default is UAEdgeTranslator.
* `OPCUA_GDS_USERNAME`, `OPCUA_GDS_PASSWORD` - A separate account for a Global Discovery Server (GDS). When set, only this account can push certificates and trust lists, and `OPCUA_USERNAME` no longer can. Set both; with just one of them, no account can push. Default is unset, so `OPCUA_USERNAME` can push. See [Provisioning](#provisioning).
* `UACLURL` - UA Cloud Library URL (e.g. https://uacloudlibrary.opcfoundation.org or https://cloudlib.cesmii.net).
* `UACLUsername` - UA Cloud Library username.
* `UACLPassword` - UA Cloud Library password.
* `OPCUA_CLIENT_USERNAME` - OPC UA client username to connect to an OPC UA asset. When unset (or empty), the session logs in anonymously. The OPC UA driver connects through an endpoint whose user token policies accept that identity, preferring secured endpoints. If the asset offers no user name token at all, the session logs in anonymously instead and a warning is logged, as the credentials are shared by all OPC UA assets. If the asset accepts neither the configured identity nor (for a user name) anonymous logins, the connection fails with `BadIdentityTokenRejected`, listing the token types the asset offers per security mode. Many PLCs accept anonymous logins only on their unsecured endpoint; to use it, set `OPCUA_CLIENT_ALLOW_UNSECURE` (or configure a user name for the secured endpoints).
* `OPCUA_CLIENT_PASSWORD` - OPC UA client password to connect to an OPC UA asset.
* `OPCUA_CLIENT_ALLOW_UNSECURE` - Set to `1` to let the OPC UA driver connect to an OPC UA asset that offers no secured endpoint, using `SecurityPolicy#None`. A secured endpoint is always preferred when the asset offers one. Unset by default, meaning connections to assets without a secured endpoint are rejected with `BadSecurityPolicyRejected`. Only use this on trusted networks, as the connection is then neither signed nor encrypted. `OPCUA_CLIENT_USERNAME`/`OPCUA_CLIENT_PASSWORD` are still only sent if the asset's user token policy encrypts them; they are never sent in plain text, and the connection fails instead.
* `DISABLE_ASSET_CONNECTION_TEST` - Set to `1` to disable the connection test when mapping an asset to OPC UA.
* `DELETE_WOT_FILE_ON_ASSET_DELETE` - Set to `1` to also delete an asset's Thing Description file (`settings/<asset name>.jsonld`) when the asset is deleted, through the OPC UA `DeleteAsset` method or the **Delete** button on the dashboard's [Assets](#assets) page. Disabled by default: deleting an asset then only offboards it (removes its OPC UA nodes, disconnects the driver and prunes its tags) and keeps the file, so the asset is onboarded again on the next restart. Thing Description files are deleted from the [WoT Files](#wot-files) page.
* `MIN_POLLING_INTERVAL_MS` - Shortest interval, in milliseconds, at which a tag is polled. Every tag is polled at its own `pollingTime` (1000 ms when not set), sub-second intervals and intervals that are not a multiple of a second included, and tags of an asset that are due at the same time are still read together (see `IBatchAsset`). A shorter `pollingTime` is raised to this minimum, which guards the device and the translator against a busy loop. Defaults to `10`. Read when an asset is onboarded. Drivers that push value changes (see `IObservableAsset`, e.g. BACnet COV) update their variables as the change arrives, independent of `pollingTime`.
* `IGNORE_PROVISIONING_MODE` - Set to `1` to ignore provisioning mode and allow access to WoT-Connectivity-related OPC UA nodes in the address space. This also takes manual control of client-certificate trust: while the issuer store is empty, untrusted client certificates are **rejected** (not auto-accepted) and must be trusted manually. See [Provisioning mode, `IGNORE_PROVISIONING_MODE` and client-certificate trust](#understanding-provisioning-mode-ignore_provisioning_mode-and-client-certificate-trust).
* `OPC_UA_GDS_ENDPOINT_URL` - The endpoint URL of an OPC UA Global Discovery Server on the network, which will then be used during network discovery.
* `DISABLE_TLS` - Set to `1` to turn off TLS for OCPP and LoRaWAN connections. Charge points then connect to port 19520, and gateways to port 5000, without any authentication.
* `OCPP_ALLOW_UNTRUSTED_CERTIFICATES` - Set to `1` to accept charge points with any certificate and under any ID on the secure OCPP port. This is insecure and only meant for the time it takes to trust the certificates of existing charge points. See [Trusting OCPP charge points](#trusting-ocpp-charge-points).
* `LORAWAN_ALLOW_UNTRUSTED_CERTIFICATES` - Set to `1` to accept gateways without a certificate, or with any certificate, and under any EUI on the secure LoRaWAN port. This is insecure and only meant for the time it takes to give existing gateways a certificate. See [Trusting LoRaWAN gateways](#trusting-lorawan-gateways).
* `OCPP_MAX_MESSAGE_BYTES` - The size limit for one message from an OCPP charge point, including all its fragments. Default is `1048576` (1 MiB). A charge point that exceeds it is disconnected with WebSocket status 1009 and can connect again.
* `LORAWAN_MAX_MESSAGE_BYTES` - The same limit for a message from a LoRaWAN gateway. Default is `65536` (64 KiB).
* `OCPP_MAX_CONNECTIONS` - The number of OCPP charge points that can be connected at the same time. Default is `100`. Further charge points are refused with HTTP status 503 and a warning in the log, while a connected charge point can always connect again. Restart UA Edge Translator after changing it.
* `LORAWAN_MAX_CONNECTIONS` - The same limit for LoRaWAN gateways. Default is `100`.
* `LORAWAN_APPKEY_<devEUI>` - Root key (AppKey) of the LoRaWAN device with this DevEUI, written in upper case. Onboarding a device fails if neither this variable nor `LORAWAN_APPKEY` is set. Root keys are only read from the environment, never from a Thing Description.
* `LORAWAN_APPKEY` - Root key for every LoRaWAN device without a variable of its own. Only use it if there is a single device.
* `LICENSE_KEY` - Activation key required by the OPC UA `License` write method. If unset, license activation requests are rejected with `BadNotSupported`. The configured value is compared in constant time against the value written by the OPC UA client.
* `WOT_MAX_FILE_BYTES` - Maximum size (in bytes) accepted per upload through the OPC UA File API (WoT Thing Descriptions and nodeset uploads). Defaults to `5242880` (5 MB). Uploads exceeding the cap are rejected with `BadOutOfMemory` so a malicious or misconfigured client cannot exhaust server memory.
* `DRIVER_ALLOWLIST_OIDC_ISSUER` - Fulcio OIDC issuer the driver allow-list signing certificate must come from. Defaults to `https://token.actions.githubusercontent.com`. See [Protocol driver allow-list (trust manifest)](#protocol-driver-allow-list-trust-manifest).
* `DRIVER_ALLOWLIST_OIDC_REPO` - GitHub `owner/repo` whose `.github/workflows/driver-pack.yml` is allowed to sign the driver allow-list manifest. Defaults to `OPCFoundation/UA-EdgeTranslator`. The loader accepts both `refs/heads/main` and `refs/tags/v*` runs of that workflow file. Override this when you publish your own driver pack from a fork.
* `DRIVER_ALLOWLIST_OFFLINE_MODE` - Set to `allow-hash-only` to permit hash-only enforcement of the driver allow-list when the Sigstore bundle is missing or cannot be verified (intended for air-gapped deployments). Unset by default, meaning the loader is **fail-closed** and refuses to load any driver if the manifest is not signed and verified.
* `REDFISH_USERNAME` - Username for authentication to Redfish assets.
* `REDFISH_PASSWORD` - Password for authentication to Redfish assets.
* `SNMP_USERNAME` - SNMPv3 user name for SNMP assets, unless the Thing Description sets `snmpv:userName`.
* `SNMP_AUTH_PROTOCOL` - SNMPv3 authentication protocol (`MD5`, `SHA1`, `SHA256`, `SHA384` or `SHA512`), unless the Thing Description sets `snmpv:authProtocol`. Defaults to `SHA1` when `SNMP_AUTH_PASSWORD` is set, otherwise no authentication.
* `SNMP_AUTH_PASSWORD` - SNMPv3 authentication passphrase (at least 8 characters). Only read from the environment, never from a Thing Description.
* `SNMP_PRIV_PROTOCOL` - SNMPv3 privacy protocol (`DES`, `3DES`, `AES128`, `AES192` or `AES256`), unless the Thing Description sets `snmpv:privProtocol`. Defaults to `AES128` when `SNMP_PRIV_PASSWORD` is set, otherwise no privacy.
* `SNMP_PRIV_PASSWORD` - SNMPv3 privacy (encryption) passphrase (at least 8 characters). Only read from the environment, never from a Thing Description.
* `SNMP_CONTEXT_NAME` - SNMPv3 context name, unless the Thing Description sets `snmpv:contextName`. Defaults to the empty (default) context.
* `PIWEBAPI_AUTH` - How the Aveva PI driver logs in to the PI Web API: `basic` or `bearer`. Unset by default, in which case no credentials are sent.
* `PIWEBAPI_USERNAME` - Username for the PI Web API. Required if `PIWEBAPI_AUTH` is `basic`.
* `PIWEBAPI_PASSWORD` - Password for the PI Web API. Required if `PIWEBAPI_AUTH` is `basic`.
* `PIWEBAPI_BEARER_TOKEN` - Access token for the PI Web API. Required if `PIWEBAPI_AUTH` is `bearer`.
* `ADS_SOURCE_AMS_NET_ID` - AMS Net ID the Beckhoff driver uses for UA Edge Translator itself, for example `192.168.0.1.1.1`. The PLC needs an AMS route to it. Defaults to the local IPv4 address followed by `.1.1`, which is wrong in a container: set it to the AMS Net ID of the route there.
* `BACNET_LOCAL_IP` - Local IPv4 address the BACnet driver uses for discovery and for connections to devices. Set it if the host has several network interfaces and devices are not found. By default, discovery uses the first active interface with a default gateway, and a connection uses the interface on the subnet of the device.
* `ROCKWELL_LOCAL_IP` - Local IPv4 address the Rockwell driver uses for Ethernet/IP discovery. Set it if the host has several network interfaces and devices are not found. Defaults to the first active interface with a default gateway.
* `DISABLE_WOTCON_REGISTRY` - Set to `1` to turn off the WoT Connectivity 1.1 registry (**preview**, enabled by default). See [WoT Connectivity 1.1 registry (preview)](#wot-connectivity-11-registry-preview).
* `WOTCON_MANAGEMENT_ROLE` - NodeId of the role required to call the asset-management methods (`CreateAsset`, `DeleteAsset`, `CreateAssetForEndpoint`, `DiscoverAssets`, `ConnectionTest`, WoT file writes). Defaults to the well-known `ConfigureAdmin` role (`i=15716`).
* `COPILOT_GITHUB_TOKEN` - GitHub token with GitHub Copilot access. When set, together with an installed [GitHub Copilot CLI](https://github.com/github/copilot-cli), **Suggest mapping** on the dashboard's [OPC UA Mappings](#opc-ua-mappings) page uses a GitHub Copilot agent, and the **Add** dialog of the [Assets](#assets) page can generate the Thing Description of an asset its protocol driver cannot browse. Unset by default, in which case only the built-in heuristic is used and Thing Descriptions are not generated. See [Configuring GitHub Copilot for Suggest mapping](#configuring-github-copilot-for-suggest-mapping).
* `COPILOT_CLI_PATH` - Path to the GitHub Copilot CLI executable used by the agent. Defaults to `copilot` (`copilot.exe` on Windows) on the `PATH`. The container image ships the CLI as `/usr/local/bin/copilot`, so this is not needed there.
* `COPILOT_MODEL` - Model the GitHub Copilot agent uses, e.g. claude-sonnet-5.5 or gpt-6.2-sol. Defaults to the Copilot CLI default (currently claude-sonnet-5.5). The model that actually answered is shown in the dashboard and logged: see [Configuring GitHub Copilot](#configuring-github-copilot-for-suggest-mapping), step 4.

## WoT Connectivity 1.1 registry (preview)

> **Preview:** this feature is built on the `OPCFoundation.NetStandard.Opc.Ua.WotCon.*` preview packages. Its address space, behavior and storage format may change in future releases.

In addition to the WoT Connectivity 1.02 asset management under `Objects/WoTAssetConnectionManagement`, UA Edge Translator hosts the WoT Connectivity 1.1 registry (based on xRegistry). It is enabled by default; set `DISABLE_WOTCON_REGISTRY=1` to turn it off.

* **Where to find it:** `Objects/Server/WoTRegistry` (namespaces `http://opcfoundation.org/UA/WoT-Con/` and `http://opcfoundation.org/UA/xRegistry/`). It exposes `CreateGroup`, `GetOrCreateGroup`, `Refresh`, `RegistryId`, `RefreshGeneration` and `Labels`. Groups and their Thing Description resources appear below it.
* **Device access:** Thing Descriptions stored in the registry are materialized into the address space and their forms are served by the installed protocol drivers, so reads, writes, actions and events reach the devices just like assets onboarded through `CreateAsset`. Companion-specification nodesets referenced by a Thing Description are fetched from the UA Cloud Library (`UACLURL`, `UACLUsername`, `UACLPassword`).
* **Storage:** registry content is persisted in `settings/wot-registry`; mount `settings` on a persistent volume to keep it across restarts.
* **Security:** registry mutations require an authenticated (non-anonymous) session over a `SignAndEncrypt` secure channel. Asset endpoints that target cloud metadata services are rejected.
* **Provisioning mode:** while the server is in provisioning mode, reads, writes and actions on registry Things are refused (unless `IGNORE_PROVISIONING_MODE` is set), matching the access restrictions of the WoT v1.02 asset management. The server still connects to a Thing's device when the Thing is materialized; only data operations are blocked.
* **Coexistence:** assets onboarded through the WoT v1.02 methods are not migrated into the registry; both mechanisms run side by side. Both share one connection per device: a registry Thing and a v1.02 asset (or several registry Things) with the same protocol driver, `base` and Thing-level connection settings (such as `securityDefinitions`, `security` and driver terms like `mcv:frame`) use the same connected asset, so devices that accept only one connection, such as a MELSEC open port, serve both. The connection is closed when its last user is removed. v1.02 assets with events keep a connection of their own.
* **Import of `settings`:** every WoT file (`*.jsonld`) in `settings` is imported into the registry at startup as a Thing Description resource named after the file. An unchanged file is skipped, so restarts do not create new versions; a changed file becomes the resource's new default version. Deleting a file from `settings` does not remove it from the registry.
* **Normalization on import:** files written for the WoT v1.02 asset management are adapted to the WoT-Binding vocabulary the registry requires, without changing the file on disk:
  * `uav:object` is added to `@type` when it only says `Thing` (the registry rejects a plain `Thing` with `WOT3001`). Thing Models (`tm:ThingModel`) are left alone.
  * The `uav` prefix is rebound to `http://opcfoundation.org/UA/WoT-Binding/`. If the file bound `uav` to another namespace (for example a companion specification), that namespace is kept as the next free `nsN` context entry, so its companion model is still loaded, and the authored `uav:mapToNodeId`, `uav:mapToType` and `uav:mapByFieldPath` terms stay in place as WoT-Binding target mappings.
  * When the file states no `uav:browsePathAnchor`, it is anchored at the Objects folder (`nsu=http://opcfoundation.org/UA/;i=85`) and a `uav:componentOf` link to the Objects folder is added, so the materialized asset appears directly below `Objects`. A stated anchor is kept as is.

## Provisioning
UA Edge Translator supports provisioning via GDS Server Push functionality as described in part 12 of the OPC UA specification. Until an issuer certificate is provided in the issuer certificate store of UA Edge Translator, it is in provisioning mode and **access to the WoT-Connectivity-related OPC UA nodes and mapped asset tags in its address space is restricted**. An issuer certificate can be provided as part of the GDS Server Push mechanism or by manually copying a certificate into the issuer certificate store found in the /app/pki/issuer/certs directory. During provisioning, all client certificates are auto-accepted by UA Edge Translator, but afterward they need to be manually trusted by copying them from the rejected certificate store to the trusted certificate store (or with the **Trust** button on the [Certificates dashboard](#certificates)), unless of course the certificates were already trusted (for example because they were provided by the GDS Server Push mechanism). These stores can also be found in the /app/pki/ folder.

A GDS can push a new application certificate and trust list at any time while UA Edge Translator is running. Its OPC UA server uses the new certificate right away. The OPC UA protocol driver uses it for the next session and reconnects by itself when a server no longer accepts the old one. The TLS servers of the LoRaWAN and OCPP drivers use it after the next restart. [MiniGDS](https://github.com/digitaltwinconsortium/ManufacturingOntologies/tree/main/Tools/MiniGDS) renews all certificates of a site on a schedule this way.

Give the GDS an account of its own with `OPCUA_GDS_USERNAME` and `OPCUA_GDS_PASSWORD`, and use a different password for each server it manages. The GDS sends its password to every server it logs on to, so a fake server then learns nothing it could use elsewhere. The account gets the OPC UA role `SecurityAdmin` and cannot call the asset-management methods or open the dashboard. The `OPCUA_USERNAME` account keeps the role `ConfigureAdmin` and can still change which certificates are trusted on the [Certificates dashboard](#certificates).


### Understanding provisioning mode, `IGNORE_PROVISIONING_MODE` and client-certificate trust

Two independent inputs determine the server's behavior: whether the **issuer certificate store** (`pki/issuer/certs`) is empty, and whether the **`IGNORE_PROVISIONING_MODE`** environment variable is set. They control two separate things — **asset-tag access** (whether OPC UA clients can read/write mapped tags) and **untrusted client-certificate handling** (whether a client whose certificate is not yet trusted is accepted or rejected):

| Issuer certs present | `IGNORE_PROVISIONING_MODE` | Asset-tag access | Untrusted client certificates |
| --- | --- | --- | --- |
| No (empty store) | unset | **Blocked** | **Auto-accepted** so a GDS can push the first issuer/trust list |
| No (empty store) | set (`1`) | **Allowed** | **Rejected** - OPC UA validates against the trusted store and the CRL |
| Yes | unset | **Allowed** | **Rejected** - OPC UA validates against the trusted/issuer stores and the CRL |
| Yes | set (`1`) | **Allowed** | **Rejected** - OPC UA validates against the trusted/issuer stores and the CRL |

Key points:

* Setting `IGNORE_PROVISIONING_MODE=1` means **"I am taking manual control of trust."** It unblocks asset-tag access *and* turns off the provisioning-mode auto-accept of untrusted client certificates, so the server is never simultaneously wide open to every client and serving tags. This is a security hardening change from earlier versions of UA Edge Translator, where the override unblocked tag access while leaving every client auto-accepted.
* When an untrusted client is rejected, its certificate is placed in `pki/rejected/certs`. Trust it by moving it to `pki/trusted/certs` — either manually, or with the **Trust** button on the [Certificates dashboard](#certificates). The running server picks up the change on the next connection attempt; no restart is required.
* Once any issuer certificate is present, untrusted clients are always rejected regardless of the override; trust is then governed by the on-disk trusted/issuer stores and their CRLs (the SDK's Part 12 validation), with `AutoAcceptUntrustedCertificates` left `false` in the configuration (the default).

## Operation

UA Edge Translator can be controlled through the use of just 2 OPC UA methods (and OPC UA file transfer functionality) readily available through the OPC UA server interface built in. The methods are:

* CreateAsset(assetName) - Creates an asset node and an OPC UA File API node below the asset node (which can be used to upload the WoT Thing Description), returning the node ID of the newly created asset node on success.
* DeleteAsset(assetNodeId) - Deletes a configured asset.

The File API node is the asset's `WoTFile` (type `WoTAssetFileType`, a subtype of `FileType`). To upload a Thing Description, call `Open` with mode `6` (write and erase existing), `Write` the document in one or more chunks, and then call `CloseAndUpdate` with the file handle: it parses the Thing Description, onboards the asset and saves it as `settings/<name>.jsonld`. The standard `Close` method releases the handle and discards an upload without changing the asset. `CloseAndUpdate` returns `Bad_InvalidState` for a handle that was not opened for writing. To read back an asset's Thing Description (whether it was uploaded, generated by `CreateAssetForEndpoint`, imported in the dashboard or loaded from `settings/` at startup), call `Open` with mode `1` (read), `Read` until an empty ByteString marks the end of the file, and `Close` the handle. The file served is the version last saved to the asset's settings file in `settings/`, so changes the translator makes to it at runtime (for example OPC UA type mappings added on the dashboard's mappings page) are returned rather than the document first uploaded; before an upload is saved, the Thing Description the asset was onboarded with is returned. The `Size` property of the `WoTFile` is the length of that Thing Description in bytes (UTF-8 JSON-LD). An asset without a Thing Description yet has an empty `WoTFile` (`Size` 0, and `Read` returns an empty ByteString right away). A read handle keeps the Thing Description of the moment it was opened, even if the asset is updated meanwhile. The `NodesetFileUpload` file below `WoTAssetConnectionManagement` is a plain `FileType`, so there `Close` applies the upload and stores the nodeset in `nodesets/`; it only accepts uploads, so `Open` with mode `1` returns `Bad_NotSupported`.

### Asset name rules

An asset is always named after the `name` field of its Thing Description, whatever its `*.jsonld` file in `settings/` is called; that name also names the asset's OPC UA node, its namespace URI, the file the asset is persisted as (`settings/<name>.jsonld`) and, for the [WoT Connectivity 1.1 registry](#wot-connectivity-11-registry-preview), the registry resource each file in `settings/` is imported as. A Thing Description without a `name` falls back to its `title` for the registry resource. Asset names supplied to `CreateAsset` / `CreateAssetForEndpoint` and the `name` field of every Thing Description (uploaded, imported or placed in `settings/`) must:

* be 1-128 characters long,
* contain only ASCII letters, digits, `.`, `_` or `-`,
* not start with `.`, and
* not contain path separators or relative-path segments (`..`, `/`, `\`, etc.).

Names that don't satisfy these rules are rejected with `BadInvalidArgument` and logged; they are never rewritten into a valid name. A file in `settings/` with an invalid Thing Description `name` is skipped at startup and by **Onboard All**. The restriction prevents a client from writing outside `settings/` or hijacking another asset's polling state through a path-traversal name.

### Property descriptions

The `description` of a Thing Description property becomes the Description attribute of its OPC UA variable, so OPC UA clients show it, for example the PLC comment a protocol driver's browse found. Properties mapped onto a field of a shared variable (`uav:mapByFieldPath`) don't set it.

### OPC UA data types of properties

The `type` of a Thing Description property selects the DataType of its OPC UA variable, as specified by OPC 10100-1 (WoT Connectivity) section 6.3.8, Table 14:

| WoT `type` | OPC UA DataType |
| --- | --- |
| `boolean` | Boolean |
| `number` | Double |
| `integer` | Int64 |
| `string` | String |
| `array` | One-dimensional array of the DataType of its `items` |
| `object`, `null` or no `type` | BaseDataType; the variable holds the value as the protocol driver returns it (Table 14 defines no mapping) |

The mapping applies to properties with and without `forms` (constants), the data of events, the arguments of actions, and Things in the [WoT Connectivity 1.1 registry](#wot-connectivity-11-registry-preview). There are three exceptions: an `object` action argument is a ByteString, an `array` action argument a String, and a constant (`const`) that is an object, or an array without an `items` type, is exposed as its JSON text in a String. A constant that does not match its `type` is left out and logged.

* **Selecting another DataType:** `uav:mapToType` on the property takes precedence, for example `"uav:mapToType": "nsu=http://opcfoundation.org/UA/;i=10"` for Float, `i=6` for Int32 or `i=9` for UInt64. On an `array` it selects the DataType of the elements. If it does not name a type the server can resolve, the `type` is used. Some protocol drivers and the UA-WoTGenerator tool add `uav:mapToType` themselves.
* **Unsigned 64-bit values:** an Int64 cannot hold values above 9223372036854775807, so a property whose device type is an unsigned 64-bit integer (`xsd:unsignedLong`, `ULINT`, `LWORD`, `Counter64`, ...) needs `"uav:mapToType": "nsu=http://opcfoundation.org/UA/;i=9"`. The Schneider, Rockwell and Siemens importers of UA-WoTGenerator, and the Beckhoff, OPC DA, OPC HDA, OPC UA, Rockwell, Siemens and SNMP drivers when they browse an asset, add it. Add it by hand to Thing Descriptions written or generated without it.

* **Conversion of values:** the value a protocol driver returns is converted to the Boolean, Double, Int64, UInt64 or String of the variable; a Modbus `xsd:short` on an `integer` property, for example, becomes an Int64. A fractional value is rounded to the nearest integer for an Int64 or UInt64, so declare scaled readings (such as Modbus with a fractional `modv:multiplier`) as `number`. Any number other than 0 is `true` for a Boolean.
* **Values that don't fit:** a value that cannot be converted, such as the text `n/a` for a `number` or an integer outside the range of the DataType, is not stored: the variable keeps its last value with the status `Bad_TypeMismatch`, and a warning is logged. In the registry, the read returns `Bad_TypeMismatch`.
* **Writes:** clients write the DataType of the variable, for example an Int64 to an `integer` property. The protocol driver converts it to the type of the device.

Earlier versions exposed every scalar property with `forms` but without `uav:mapToType` as Float, and `integer` constants and action arguments as Int32. Assets onboarded with such a version get the DataTypes above when they are loaded at the next start; add `uav:mapToType` to a property to keep the former DataType.

## Publishing and Control over MQTT, Kafka and NATS

UA Edge Translator can send the data of its assets to a message broker and execute commands it receives from one. It includes the functionality of UA Cloud Publisher and UA Cloud Commander, but works directly on the data in the translator: no OPC UA client, no OPC UA session and no `publishednodes.json` file are involved.

* **Publishing** (`PUBLISHING_ENABLED=1`) sends everything the assets' WoT files describe as [OPC UA PubSub](https://reference.opcfoundation.org/Core/Part14/v105/docs/) JSON messages: properties, constants and events.
* **Control** (`CONTROL_ENABLED=1`) executes OPC UA PubSub action requests: read, read history, write, and call actions of the assets.

Both are off by default. They are configured with the environment variables below or, without a restart, on the [Publishing](#publishing) and [Control](#control) pages of the dashboard.

### Brokers and topics

There are four paths, each with its own broker, protocol (`MQTT`, `Kafka` or `NATS`) and topic: `DATA`, `METADATA`, `COMMANDS` and `RESPONSES`. The settings of a path start with `PUBSUB_<path>_`, for example `PUBSUB_DATA_BROKER_URL`:

| Variable `PUBSUB_<path>_...` | Default | Description |
| --- | --- | --- |
| `PROTOCOL` | `MQTT` | `MQTT`, `Kafka` or `NATS`. |
| `BROKER_URL` | | Host name of the broker, optionally with a port and, for MQTT over WebSockets, the scheme `ws://` or `wss://`. Kafka accepts a comma-separated list of brokers. |
| `BROKER_PORT` | by protocol | MQTT `8883` (`1883` without TLS), Kafka `9093` (`9092` without TLS), NATS `4222`. |
| `USERNAME`, `PASSWORD` | | Credentials at the broker. A password without a username is used as a NATS token. |
| `USE_TLS` | `1` | Encrypts the connection. |
| `ALLOW_UNTRUSTED_CERTIFICATE` | `0` | Accepts any broker certificate. For testing only. |
| `USE_CLIENT_CERTIFICATE` | `0` | Authenticates with the OPC UA application certificate. |
| `USE_CUSTOM_CERTIFICATE` | `0` | Authenticates with the client certificate uploaded on the dashboard instead. |
| `CREATE_SAS_TOKEN` | `0` | Creates an Azure IoT Hub SAS token from the device key in `PASSWORD` (MQTT only). |
| `TOPIC` | `<publisher name>.<path>` | Topic, Kafka topic or NATS subject, for example `UAEdgeTranslator.data`. |

A path without a `BROKER_URL` uses the broker of another path, and only its own `TOPIC` applies: metadata and commands use the data broker, and responses use the command broker. For a single broker, it is enough to configure the `DATA` path. Paths with the same broker settings share one connection.

`PUBSUB_PUBLISHER_NAME` (default: `APP_NAME`) is the PublisherId of the messages and the client name at the brokers, so it must differ between translators at the same broker.

A minimal configuration that publishes to an MQTT broker and accepts commands from it:

```bash
-e PUBLISHING_ENABLED=1 -e CONTROL_ENABLED=1 -e PUBSUB_DATA_BROKER_URL=mqtt.example.com -e PUBSUB_DATA_USERNAME=edge -e PUBSUB_DATA_PASSWORD=<password>
```

MQTT 5 is used, or MQTT 3.1.1 for brokers that do not support it. Data is sent with QoS 1. For Azure IoT Hub, set:

| Variable | Value |
| --- | --- |
| `PUBSUB_PUBLISHER_NAME` | `<device ID>` |
| `PUBSUB_DATA_BROKER_URL` | `<hub>.azure-devices.net` |
| `PUBSUB_DATA_USERNAME` | `<hub>.azure-devices.net/<device ID>/?api-version=2018-06-30` |
| `PUBSUB_DATA_PASSWORD` | primary key of the device |
| `PUBSUB_DATA_CREATE_SAS_TOKEN` | `1` |
| `PUBSUB_DATA_TOPIC`, `PUBSUB_METADATA_TOPIC` | `devices/<device ID>/messages/events/` |
| `PUBSUB_COMMANDS_TOPIC` | `$iothub/methods/POST/#` |
| `PUBSUB_RESPONSES_TOPIC` | `$iothub/methods/res/` |

### Publishing asset data

Once publishing is enabled, every property, constant and event in a WoT file is published; nothing has to be selected. Assets added, changed or deleted later are taken into account automatically. Things that only exist in the [WoT Connectivity 1.1 registry](#wot-connectivity-11-registry-preview) are published as well; the translator polls them while publishing is enabled.

Values are polled at the interval in the WoT file (for example `modv:pollingTime`). `PUBLISHING_MODE` decides which of them are sent:

* `change` (default): a value is sent when it or its status changes, and with `PUBLISHING_HEARTBEAT_INTERVAL` also when it stays the same for that long.
* `interval`: a value is sent each time it is polled, i.e. at the interval in the WoT file.

| Variable | Default | Description |
| --- | --- | --- |
| `PUBLISHING_ENABLED` | `0` | Turns publishing on. |
| `PUBLISHING_MODE` | `change` | `change` or `interval`. |
| `PUBLISHING_HEARTBEAT_INTERVAL` | `0` | Seconds after which an unchanged value is sent again in `change` mode; `0` turns this off. |
| `PUBLISHING_SKIP_FIRST` | `0` | Does not send the first value of a variable after a start. |
| `PUBLISHING_INCLUDE_ASSET_NAME` | `0` | Puts the asset name in front of the field names, as in `Pump1.Speed`. |
| `PUBLISHING_SEND_INTERVAL` | `1` | Seconds values are collected for before a message is sent; `0` sends as soon as the queue is empty. |
| `PUBLISHING_MESSAGE_SIZE` | `262144` | Maximum size of a message in bytes. `0` together with a send interval of `0` sends one message per value. |
| `PUBLISHING_QUEUE_CAPACITY` | `1000` | Number of values the message queue holds; further values are dropped and counted. |
| `PUBLISHING_STORE_LIMIT` | `1024` | Megabytes of unsent messages kept on disk, see [Store and forward](#store-and-forward). |
| `PUBLISHING_REVERSIBLE_ENCODING` | `0` | Uses the reversible OPC UA JSON encoding, which includes the type information. |
| `PUBLISHING_OMIT_HEADER` | `0` | Leaves out the NetworkMessage header, so that a data message is a plain JSON array. |
| `PUBLISHING_METADATA` | `0` | Sends metadata messages, which describe the published values. |
| `PUBLISHING_METADATA_INTERVAL` | `30` | Seconds between repeated metadata and constant values; `0` sends them once. |
| `PUBLISHING_CLOUDEVENTS` | `0` | Sends metadata messages as [CloudEvents](https://cloudevents.io/). |
| `PUBLISHING_STATUS_MESSAGES` | `0` | Sends status messages at the diagnostics interval. |
| `PUBLISHING_CONNECTION_MESSAGES` | `0` | Sends a connection message whenever something new is published. |
| `PUBLISHING_DIAGNOSTICS_MESSAGES` | `1` | Publishes the publisher's own counters along with the data, see [Diagnostics messages](#diagnostics-messages). |
| `PUBLISHING_DIAGNOSTICS_INTERVAL` | `30` | Seconds between diagnostics and status messages; `0` turns both off. |

While the server is in [provisioning mode](#provisioning), no asset data is published.

### Format of published messages

A data message (`ua-data`) holds one entry per value. The `DataSetWriterId` identifies the variable, and `UaType` is the number of the OPC UA built-in type. As the OPC UA JSON encoding requires, 64-bit integers are strings:

```json
{
  "MessageId": "1798288405614",
  "MessageType": "ua-data",
  "PublisherId": "UAEdgeTranslator",
  "Messages": [
    {
      "DataSetWriterId": 63116,
      "Timestamp": "2026-12-26T12:33:42.7089166Z",
      "Payload": {
        "Speed": { "UaType": 23, "Value": { "UaType": 8, "Value": "1450" } }
      }
    }
  ]
}
```

The metadata message (`ua-metadata`) of the same `DataSetWriterId` names the variable, for example `nsu=http://opcfoundation.org/UA/Pump1/;s=Speed`, and its DataType. It is sent when a variable is first published and then repeated.

With `PUBLISHING_CLOUDEVENTS=1`, the header of a metadata message becomes CloudEvents attributes: `ce_` headers for Kafka, `ce-` headers for NATS and user properties for MQTT, which requires MQTT 5.

### Diagnostics messages

With `PUBLISHING_DIAGNOSTICS_MESSAGES=1`, the publisher's own counters are published every `PUBLISHING_DIAGNOSTICS_INTERVAL` seconds as data messages. The nodes (`nsu=http://opcfoundation.org/UA/CloudPublisher/;s=<name>`), names and DataTypes are those of UA Cloud Publisher, so its dashboards work with the translator as well. As the translator reads the assets without an OPC UA client, the OPC UA counters describe the assets instead:

| Name | DataType | Value |
| --- | --- | --- |
| `ConnectedToBroker` | Boolean | Whether the data broker is connected. |
| `ConnectedToAltBroker` | Boolean | Whether the metadata broker is connected; false if it is the same as the data broker. |
| `NumOpcSessions` | Int32 | Connected assets. |
| `NumOpcSubscriptions` | Int32 | Groups of nodes of a connected asset that are polled at the same interval, at least one per asset. |
| `NumOpcMonitoredItems` | Int32 | Published nodes, without the paused ones. |
| `QueueCapacity`, `QueueCount` | Int32, Int64 | Values the queue can hold, and holds. |
| `EnqueueFailures` | Int64 | Values dropped because the queue was full. |
| `SentMessages` | Int64 | Messages sent since the start. |
| `BrokerMessageSize` | Int64 | Average size of these messages in bytes. |
| `BrokerMessageLatency` | Int64 | Average milliseconds the broker took to accept the last 100 messages. |
| `BrokerMessagesSecond`, `NumOpcMonitoredItemsSecond` | Float | Messages and values sent per second. |
| `BrokerMessageSendFailures` | Int64 | Messages that could not be sent. |
| `StoredMessagesLeftToSend` | Int64 | Messages on disk that wait for the broker. |
| `CurrentWorkingSetMBs` | Int64 | Memory the translator uses, in megabytes. |

### Store and forward

Values are queued in memory, so a slow broker does not delay the polling of the assets. Messages the data broker does not accept are written to `settings/unsent-messages/` and sent once it is reachable again, also after a restart. When `PUBLISHING_STORE_LIMIT` is reached, the oldest messages are dropped first. A message that a connected broker refuses ten times is dropped.

After an outage, current values can arrive before stored ones, so use the `Timestamp` of a value rather than the order of arrival. Metadata is not stored, because it is repeated.

### Controlling assets

> **Everyone who may send to the command topic can operate the assets.** Restrict access to it at the broker and use TLS.

Once `CONTROL_ENABLED=1` is set, the translator subscribes to the command topic and executes one command after the other. These rules apply:

* Nodes are named by namespace URI, for example `nsu=http://opcfoundation.org/UA/Pump1/;s=Speed`, as in the metadata messages. They must belong to an asset or a registry Thing of this translator.
* Reading returns the last polled value. The values of Things that only exist in the registry are read from the asset.
* Properties that are read-only in the WoT file cannot be written, and values must fit the DataType of the variable.
* History can be read if the protocol driver supports it, with at most 10,000 values per command.
* While the server is in [provisioning mode](#provisioning), commands are rejected.
* Commands that waited longer than their timeout are discarded.

#### Action requests

A command is a `ua-action-request` message. `ActionTargetId` selects the operation, and `Payload` holds its parameters:

```json
{
  "MessageId": "32235f26-4a3a-4a56-9f1f-2b6f8a2f0a11",
  "MessageType": "ua-action-request",
  "PublisherId": "UAEdgeTranslator",
  "Timestamp": "2026-12-26T12:01:00Z",
  "ResponseAddress": "my/response/topic",
  "CorrelationData": "0RKKl/tHJHSvFF7Gp+vdBw==",
  "RequestorId": "MyCloudApp",
  "TimeoutHint": 15000,
  "Messages": [
    {
      "DataSetWriterId": 1,
      "ActionTargetId": 3,
      "RequestId": 1,
      "ActionState": 1,
      "Payload": {
        "NodeId": "nsu=http://opcfoundation.org/UA/Pump1/;s=Mode",
        "ValueToWrite": { "UaType": 8, "Value": "3" }
      }
    }
  ]
}
```

| `ActionTargetId` | Operation | `Payload` |
| --- | --- | --- |
| 1 | Read | `NodeId` |
| 2 | Read history | `NodeId`, `StartTime`, `EndTime` |
| 3 | Write | `NodeId`, `ValueToWrite` |
| 4 | Call an action | `MethodNodeId`, `Arguments` (a list of values), `ParentNodeId` (optional) |

Values are written as `{"UaType": 8, "Value": "3"}` or in the older form `{"Type": 8, "Body": 3}`; the numbers are those of the [OPC UA built-in types](https://reference.opcfoundation.org/Core/Part6/v105/docs/5.1.2). `TimeoutHint` is in milliseconds and defaults to 15 seconds. The `Endpoint` that UA Cloud Commander requires is ignored.

An action is called on the asset it belongs to, so `ParentNodeId` can be left out or empty. Leave it out for the actions of an asset: the NodeId of the asset's object is numbered in the order in which assets are onboarded and can change with a restart, while `MethodNodeId` stays the same. To acknowledge an alarm with a Method of its type (e.g. `i=9111`), `ParentNodeId` must name the alarm.

#### Action responses

The response goes to the `ResponseAddress` of the request, else to the reply topic of the MQTT or NATS message, else to `PUBSUB_RESPONSES_TOPIC`. `Status` is the OPC UA StatusCode (0 is Good); a failed command has an `Error` instead of a `Result`:

```json
{
  "MessageId": "b0a3f9d2-6d3a-4b3f-9c7e-1f2a3b4c5d6e",
  "MessageType": "ua-action-response",
  "PublisherId": "UAEdgeTranslator",
  "Timestamp": "2026-12-26T12:01:00.5123534Z",
  "CorrelationData": "0RKKl/tHJHSvFF7Gp+vdBw==",
  "RequestorId": "MyCloudApp",
  "Messages": [
    {
      "DataSetWriterId": 1,
      "ActionTargetId": 1,
      "MessageType": "ua-action-response",
      "RequestId": 1,
      "ActionState": 2,
      "Status": 0,
      "Payload": { "Result": "3" }
    }
  ]
}
```

#### Commands that control publishing

The command topic also accepts the commands of UA Cloud Publisher, such as `{"Command": "GetPublishedNodes", "CorrelationId": "c1", "TimeStamp": "2026-12-26T12:01:00Z"}`. Because everything is published automatically, they pause and resume nodes rather than add and remove them:

| `Command` | Effect |
| --- | --- |
| `UnpublishNodes` | Pauses the nodes in `OpcNodes` (`Id`) and `OpcEvents` (`ExpandedNodeId`). |
| `UnpublishAllNodes` | Pauses all nodes. |
| `PublishNodes` | Resumes the named nodes, or all when none is named. |
| `GetPublishedNodes` | Returns the published nodes. |
| `GetInfo` | Returns the publisher's counters in `Status`, as the same JSON object (`PublisherStartTime`, `ConnectedToBroker`, `SentMessages`, ...) that UA Cloud Publisher returns. |

Paused nodes stay paused after a restart (`settings/paused-nodes.json`); the [Publishing](#publishing) page shows their number and can resume them. Commands older than 15 seconds are discarded.

## Web UI

Alongside the OPC UA control/data plane, UA Edge Translator hosts a lightweight **web dashboard** for observing a running instance at a glance and for performing basic management tasks. It is a Blazor Server application bundled with the server and started automatically, served over HTTP on the **fixed port `8081`**, separately from the OPC UA endpoint (`opc.tcp://<host>:4840`). Pages refresh automatically and always reflect live state.

> **Accessing the dashboard:** open `http://localhost:8081`. When running in Docker with the default bridge networking, publish the port by adding `-p 8081:8081` to your `docker run` command; with `--network=host` it is reachable directly on the host. The port is declared via `EXPOSE 8081` in the [Dockerfile](UAServer/Dockerfile).
>
> **Authentication is mandatory.** The dashboard is protected with HTTP Basic authentication using the same `OPCUA_USERNAME` / `OPCUA_PASSWORD` credentials required to start the server (see [Mandatory Environment Variables](#mandatory-environment-variables)). Every request must supply these credentials; unauthenticated requests receive `401 Unauthorized`. Because HTTP Basic sends credentials Base64-encoded (not encrypted), still avoid exposing port `8081` directly to untrusted networks and place it behind a TLS-terminating reverse proxy when remote access is required.

The UI provides the following sections:

> **Version:** UA Edge Translator and its protocol drivers are versioned `major.minor.patch.build`, e.g. `1.3.0.42`. The version is set by `VersionPrefix` in [Directory.Build.props](Directory.Build.props); the build number is the GitHub Actions run number of the workflow that built the image or driver pack (`/p:BuildNumber=<n>`) and `0` for local builds. The full version is shown below the product name in the sidebar, on the Overview page (together with the build number and commit) and for each driver on the Protocol Drivers page; it is also reported as the OPC UA server's `SoftwareVersion` and `BuildNumber`.

### Overview

A live summary of the host: headline counters for connected vs. configured devices, loaded WoT files, available protocol drivers and current memory usage (working set), together with the application identity (name, Application/Product URIs, version, .NET runtime, host name and uptime) and the configured OPC UA server endpoints. A banner appears while the server is in [provisioning mode](#provisioning).

![UA Edge Translator — Overview page](docs/screenshots/diagnostics-overview.png)

### OPC UA Settings

The effective server configuration as resolved by the OPC UA stack: endpoints, enabled security policies and user-token policies, session limits, transport quotas, and security settings (auto-accept untrusted certificates, SHA-1 policy, minimum certificate key size, application certificate subject).

![UA Edge Translator — OPC UA Settings page](docs/screenshots/diagnostics-opcua-settings.png)

### Address Space

An OPC UA address-space browser for the running server. The left pane is a tree rooted at the server's `Root` folder, so both the instance hierarchy (`Objects`) and the type hierarchy (`Types` — ObjectTypes, VariableTypes, DataTypes and ReferenceTypes) are browsable, alongside `Views`. Each node carries a badge indicating its NodeClass, explained by the legend above the tree, and variable nodes show their **current value inline, refreshed every second**. Complex values (structures/UDTs) are decoded into their named fields rather than shown as raw bytes. A **namespace** dropdown highlights every node belonging to the selected namespace in bold, which makes it easy to see exactly what a given asset or companion specification contributes to the address space. Selecting a node shows its details on the right: attributes, the value block (value, status, timestamps, data type, value rank and access levels), decoded structure fields, and the node's forward and inverse references. The tree is re-browsed periodically so assets onboarded while the page is open appear automatically.

![UA Edge Translator — Address Space page](docs/screenshots/diagnostics-addressspace.png)

### Assets

The southbound asset connection status — one row per onboarded asset, showing its name, detected protocol, remote endpoint, mapped tag count and a connected/disconnected status pill. A **Delete** button on each row offboards the asset through the same code path as the OPC UA `DeleteAsset` method. Its Thing Description file is kept in `settings/` unless [`DELETE_WOT_FILE_ON_ASSET_DELETE`](#optional-environment-variables) is set. An **Add** button in the page header asks for an asset endpoint and name, and a **Discover** button asks every protocol driver for assets on the network (`DiscoverAssets`) and lists each new endpoint as an extra row with an editable asset name and a **Create** button. Both browse the asset and onboard it (`CreateAssetForEndpoint`).

Some protocols cannot list the data points of an asset: Modbus TCP and RTU, HTTP, Matter, LoRaWAN, KNX and Mitsubishi MC protocol. Their drivers throw `NotImplementedException` from `BrowseAndGenerateTDAsync`, so `CreateAssetForEndpoint` returns `BadNotImplemented` with the driver's reason and creates no asset. The dialog then switches to **Generate Thing Description**:

1. Enter the asset's **Manufacturer**, **Model** and, optionally, its **Firmware / revision**, and press **Generate**. While the dialog opens, it asks the protocol driver for the make, model and version the asset reports about itself (`GetAssetIdentityAsync`, see [Driver-level extensions](#driver-level-extensions)) and fills in the fields you have left empty; what you type is never overwritten. The query gives up after 10 seconds, and when the asset reports nothing (or does not answer), the dialog says so and you enter the values yourself. A [GitHub Copilot SDK](https://github.com/github/copilot-sdk) agent writes the Thing Description from what it knows of the asset's user or communication manual, following the [LLM prompt](#option-b-generate-the-thing-description-from-the-user-manual-using-an-llm) below. It works only through tools: one returns an example Thing Description of the driver's binding (embedded from `Samples/`), and one checks each submitted Thing Description and returns its problems until it is accepted. The check sets the asset's `name`, `id` and `base`, makes a Thing Model a Thing Description, removes projection terms (map the asset on the [OPC UA Mappings](#opc-ua-mappings) page afterward), rejects `{{placeholders}}` and requires at least one property (for LoRaWAN, an event) with a form that the protocol driver accepts. When the agent does not know the asset, it says so instead of guessing. **Stop** cancels the agent, which gives up after five minutes.
2. Review the generated Thing Description, edit the JSON as needed and press **Create asset**. The dialog shows the agent's summary and the model it ran on. The Thing Description is checked with the driver again, then onboarded and saved to `settings/<name>.jsonld` like an [imported WoT file](#wot-files). **Back** returns to the make and model.

Generating needs the [GitHub Copilot settings](#configuring-github-copilot-for-suggest-mapping); without them, the dialog says what is missing and links to the [Settings](#settings) page. An LLM can be wrong: check the generated addresses, data types, byte and word order and scaling factors against the manual before creating the asset, and test-read the asset afterward. For KNX the group addresses come from the ETS project, and for a Mitsubishi PLC the data depends on its program, so the agent only describes the documented device data there. Over OPC UA, a client creates such an asset with `CreateAsset` and a Thing Description upload instead.

![UA Edge Translator — Assets page](docs/screenshots/diagnostics-devices.png)

### Protocol Drivers

The loaded southbound protocol drivers — one row per registered driver, showing its URI scheme, WoT binding URI, owning assembly and version (including the build number). Drivers are discovered as DLLs from the `drivers/` folder at startup.

![UA Edge Translator — Protocol Drivers page](docs/screenshots/diagnostics-protocol-drivers.png)

### WoT Files

The loaded Thing Descriptions. The left pane lists every `*.jsonld` file in `settings/`; selecting one shows its parsed summary (name, description, base URI, property and action counts, size and last-modified time) and the document itself in either a collapsible **Tree** view — the `properties`, `actions` and `events` maps are expanded one level by default so each affordance is visible, while everything else starts collapsed — or a **Raw** JSON-LD view. An **Import WoT File** button in the page header opens a file picker and onboards the chosen Thing Description into the running server: it is parsed, its asset and address-space nodes are created, and the file is saved to `settings/` so it persists across restarts and appears in the list. The file picker also accepts **Thing Models** (`tm:ThingModel`, for example the `*.tm.jsonld` files produced by [UA-WoTGenerator](#generating-wot-thing-descriptions-from-plc-engineering-tools) or an [LLM](#option-b-generate-the-thing-description-from-the-user-manual-using-an-llm)), and Thing Descriptions that still contain `{{placeholders}}`. These cannot be onboarded as they are, so a **Create Thing Description** dialog opens instead. It lists every placeholder found in the document with an input for its value, and asks for the Thing Description **Name**, which names the asset, its `settings/<name>.jsonld` file and its OPC UA namespace (letters, digits, `.`, `_` and `-`). The name is prefilled when the document already has one without placeholders. **Create & Import** substitutes the values, removes the `tm:ThingModel` marker, sets the name, and imports the resulting Thing Description like any other file. **Cancel** imports nothing. An **Onboard All** button onboards every file in `settings/` whose asset is not loaded yet; files whose asset (identified by the Thing Description `name`) is already onboarded are skipped, and a summary reports how many were onboarded, skipped and failed. The selected file also has a **Delete** button that offboards its asset, if loaded — removing the OPC UA nodes, disconnecting the southbound driver and pruning its mapped tags — and deletes the `*.jsonld` file from `settings/`. This is the only place the dashboard deletes Thing Description files. Both actions reuse the same onboarding/teardown code paths as the OPC UA control interface, and the list refreshes automatically.

![UA Edge Translator — WoT Files page](docs/screenshots/diagnostics-wot-files.png)

### Publishing

The status and configuration of [publishing](#publishing-asset-data): counters for published nodes, sent, queued and stored messages, throughput, broker latency and dropped values, the state of the data and metadata connections with the last error, and all settings of these two paths. Settings that are either on or off are switches. **Save and apply** at the top right of the page stores the settings in `settings/translator-settings.json` and applies them right away, without a restart. A client certificate for the brokers can be uploaded here as well; it is stored without a password in `settings/broker-client-certificate.pfx`, so protect the settings folder.

### Control

The status and configuration of [control](#controlling-assets): counters for received, succeeded, failed and discarded commands, the most recent commands with their target and result, the state of the command and response connections, and all settings of these two paths.

### OPC UA Mappings

The [UA WoT Mapper](#ua-wot-mapper) built into the dashboard, at `/mappings` (the former `/projections` URL still opens it): it maps the properties of a Thing Model or Thing Description onto OPC UA types by drag and drop, writing the `uav:mapToNodeId`, `uav:mapToType` and `uav:mapByFieldPath` projection terms, and applies the result to the running server. Unlike the standalone tool, it starts no OPC UA server of its own; it maps onto the types of the running translator.

* **Left pane - WoT properties.** Choose a Thing Description from `settings/` in the **WoT file** dropdown, or open a Thing Model or Thing Description with **Open File**. Each property shows its target `NodeId`, which defaults to `s=<property name>` and can be edited inline by clicking it (**Enter** applies, **Escape** discards), and, once mapped, the OPC UA type and field path. **Remove mapping** removes a mapping again. A Thing Model has a **Create Thing Description...** button that fills in its `{{placeholders}}`, removes the `tm:ThingModel` marker and sets the Thing Description `name`.
* **Right pane - OPC UA types.** The server's `Types` folder, core types and every loaded companion model included, with the **Namespace** dropdown highlighting the types of one namespace. More companion models can be loaded into the running server: by namespace URI with **Load**, from the `nodesets/` folder or the [UA Cloud Library](https://uacloudlibrary.opcfoundation.org/) (when `UACLURL`, `UACLUsername` and `UACLPassword` are set), with their required models, or by uploading `NodeSet2` files with **Upload NodeSet2**. Several files can be selected at once, typically a companion model together with the nodesets it requires: all of them are stored in `nodesets/` before any is loaded, then they are loaded in dependency order (required models first), whatever order they were selected in. A required model that was not selected is looked up in `nodesets/` and the UA Cloud Library, and one that cannot be found is reported. While the [WoT Connectivity registry](#wot-connectivity-11-registry-preview) is enabled, they are loaded the way its projections load them; otherwise they are loaded the way onboarding a Thing Description loads the namespaces of its `@context`.
* **Mapping.** Drag a DataType, an ObjectType or a Variable (which maps onto its DataType) onto a property, or select it in the tree and press **Map selected type** on the property. Structures are mapped through one of their fields and ObjectTypes through one of their variables, picked in a dialog that preselects the one named like the property. Each companion namespace a mapping uses is declared in the document's `@context`.
* **Suggest mapping.** Proposes mappings for every unmapped property. It classifies the asset from the document's title, description, `@type`, protocol and property names (for example an energy meter, a pump or a drive), then matches each property against the fields and variables of the loaded companion-model types by name (with synonyms, abbreviations and phase names such as `L1`/`L2`/`L3` -> `A`/`B`/`C` or `L1-L2` -> `A_b`), unit and data-type compatibility. Properties that land on fields of the same structure, for example `CurrentL1`..`CurrentL3` on the three fields of a phase structure, share one target `NodeId` (`s=Current`). If too few properties fit the loaded types, it ranks the companion models available in `nodesets/` and the UA Cloud Library for the asset, previews the best candidates, and loads the one that maps the most properties (up to two models) with its required models before mapping again. Suggested properties show a **Suggested NN%** badge whose tooltip gives the reason. Review the suggestions, change or remove any of them, and press **Save & Apply**; nothing is saved until then. When the [GitHub Copilot settings](#configuring-github-copilot-for-suggest-mapping) are configured, a [GitHub Copilot SDK](https://github.com/github/copilot-sdk) agent does the work with tools that describe the Thing, search the loaded types and the companion models, preview and load a model, and propose a mapping (proposals with incompatible data types are rejected). The heuristic then maps any properties the agent left, and it runs on its own when the agent is not configured or fails.
* **Save & Apply.** Saves the Thing Description to `settings/<name>.jsonld` and onboards its asset with the mappings, replacing the asset and file it was opened from, through the same code paths as the [WoT Files](#wot-files) page. When the registry is enabled, the file is also imported into it. **Download** saves the mapped document locally instead.

![UA Edge Translator — OPC UA Mappings page](docs/screenshots/wotmapper.png)

#### How "Suggest mapping" works

The suggester (the `ProjectionSuggestions` library, shared with the [UA WoT Mapper](#ua-wot-mapper)) has two layers: a deterministic heuristic that always works, and an optional GitHub Copilot agent that uses the same building blocks. The heuristic always maps whatever the agent leaves unmapped.

1. **Profiling the document.** The title, description, `@type`, `base` protocol and property names, titles and units are split into tokens.
   * Synonyms and abbreviations are normalized: `temp` -> `temperature`, `SN` -> `serial`, `FAULT` -> `error`, `Scrap`/`Reject` -> `defective`, `Parts` -> `count`.
   * Phase names are normalized: `L1`/`Ph1`/`PhaseA` -> phase 1, and `L1-L2` -> phases 1-2.
   * Units add their quantity, for example `V` adds voltage.
   * ISA-5.1 instrument tags add their measured variable: `FT101`, `PIC-201` or `LT_301A` read as a flow, pressure or level instrument.
   * The asset is then classified into a category, such as an energy meter, pump, drive, robot, machine tool, packaging machine, food and beverage production line or chemical, oil or gas process plant. Header tokens count more than property names, which include the machine names of their tag prefixes (`Packer.mGoodParts`), so a line of mixers, ovens and packers whose machines also meter their energy is a production line rather than an energy meter. Packaging machines and food and beverage lines point to [PackML](http://opcfoundation.org/UA/PackML/) and the [Weihenstephan Standards](http://opcfoundation.org/UA/Weihenstephan/); chemical, oil and gas process plants (reactors, tanks, separators, wellheads, transmitters, ISA-tagged instruments) point to [PA-DIM](http://opcfoundation.org/UA/PADIM/) by default.
2. **Matching properties to types.** Every unmapped property is scored against every field of each loaded structure DataType and every variable of each loaded ObjectType.
   * An identical name scores 1.0. Otherwise the score combines the token overlap with how much of the field name the shared tokens explain.
   * Related words count for most of a shared one: a PLC's `FAULT_Code` matches the Weihenstephan `WSAlarmCode` (the `WS` prefix is ignored), and a `Recipe_ID` matches PackML's `ProductID`. A match that rests only on an identifier word such as `ID`, `Name` or `Number` counts less.
   * The score is then weighted by data-type compatibility (a WoT `number` on a `Float` scores high, a `boolean` on a `String` low).
   * It gets a small bonus when the type name and model match the document's tokens, and a small penalty for abstract types.
   * Types that serve several properties are preferred, so one asset maps onto one model.
   * A property is only suggested when its best match scores at least 0.5.
3. **Grouping into shared NodeIds.** Properties that map onto different fields of the same type, and whose names differ only by those fields, share one target `NodeId`. For example, `CurrentL1`..`CurrentL3` become `s=Current` with field paths `A`, `B` and `C`, so they form one structured value. NodeIds you edited by hand are kept.
4. **Loading companion models.** If less than 60% of the unmapped properties are covered, the engine looks for more models, up to two:
   * It searches the UA Cloud Library (`/infomodel/find`) for the document's title and description words and the model hints of its category (for example `pnem`, `energy`, `packml`, `padim`). The search matches the models' titles, descriptions, namespace URIs and keywords, and returns them, so a model whose namespace URI says little about it can still be found.
   * It ranks the companion models available in `nodesets/` and the UA Cloud Library against the asset's tokens and category: by the words of their namespace URI and, for the models the search found, of their title and keywords (and, counting less, their description). If the search fails, the namespace URIs alone are ranked.
   * It downloads the five best and parses their NodeSet2 files offline, without loading anything into the server.
   * It loads the model that adds the most matching score (with its required models), then matches again. The models it previewed stay candidates, so the runner-up (for example Weihenstephan next to PackML) can be loaded second without downloading it again.
   * Notes on the page explain when no model is available, fits, or can be loaded.
5. **The GitHub Copilot agent (optional).** When `COPILOT_GITHUB_TOKEN` is set and the Copilot CLI is installed, a [GitHub Copilot SDK](https://github.com/github/copilot-sdk) agent does the work instead. It can only use tools to:
   * describe the Thing;
   * search the loaded types and the available companion models (through the UA Cloud Library search; a `type:` keyword such as `type:PumpType` finds the models that define a type of that name);
   * preview and load a model (at most three per run);
   * see the heuristic's suggestions;
   * propose mappings, which are validated, with incompatible data types rejected.

   The agent's proposals are grouped like the heuristic's. If the agent isn't configured, fails or proposes nothing, the heuristic runs alone and a note says why.
6. **Review.** The suggestions are written into the document as `uav:mapToType`, `uav:mapByFieldPath` and `uav:mapToNodeId`. Each one shows a **Suggested NN%** badge with its reason, and the type tree highlights any newly loaded model. Nothing is saved until **Save & Apply**, and any suggestion can be changed or removed before then.

Matching works on names, so properties with cryptic names such as `R40001` are only suggested when their title or description says what they measure.

#### Configuring GitHub Copilot for Suggest mapping

The GitHub Copilot agent is optional. It needs a GitHub account with GitHub Copilot access, a token for that account and the GitHub Copilot CLI. Until all of them are in place, **Suggest mapping** uses the heuristic alone, and a note on the page says what is missing.

1. **Get a token.** Use one of:
   * a fine-grained personal access token with the **Copilot Requests** permission;
   * the token of a signed-in [GitHub CLI](https://cli.github.com/): run `gh auth login`, then `gh auth token`.

   Classic personal access tokens (`ghp_...`) are not supported by the Copilot CLI.
2. **Install the GitHub Copilot CLI.**
   * **Container image:** nothing to do. The image ships the CLI as `/usr/local/bin/copilot` (amd64 and arm64), and the agent finds it on the `PATH`.
   * **Host (running from Visual Studio or `dotnet run`):** install it with `npm install -g @github/copilot`. On Linux and macOS, the `copilot` command npm adds to the `PATH` is found automatically. On Windows, npm only adds `copilot.cmd`/`copilot.ps1` wrappers to the `PATH`, but UA Edge Translator looks for `copilot.exe`. Set `COPILOT_CLI_PATH` to the native executable inside the package: `%APPDATA%\npm\node_modules\@github\copilot\node_modules\@github\copilot-win32-x64\copilot.exe` (`copilot-win32-arm64` on Arm64). Write the path out in full, because `%APPDATA%` is not expanded.
3. **Configure UA Edge Translator.** Set `COPILOT_GITHUB_TOKEN`, and optionally `COPILOT_CLI_PATH` and `COPILOT_MODEL` (see [Optional Environment Variables](#optional-environment-variables)), in one of these ways:
   * **Dashboard:** on the [Settings](#settings) page, edit the variables in the **GitHub Copilot** group. They are saved to `settings/translator-settings.json` and take effect on the next **Suggest mapping**, without a restart.
   * **Visual Studio:** add them to the `environmentVariables` of the launch profile in `UAServer/Properties/launchSettings.json`. Keep the token out of Git with `git update-index --skip-worktree UAServer/Properties/launchSettings.json` (see [CONTRIBUTING.md](CONTRIBUTING.md)).
   * **Docker:** add `-e COPILOT_GITHUB_TOKEN="REPLACE_ME"` to the `docker run` command in [Running UA Edge Translator from a Docker environment](#running-ua-edge-translator-from-a-docker-environment).
   * **Kubernetes (Helm):** add the token to the credentials `Secret` and wire it as an environment variable with `credentials.extraKeys`:

     ```
     kubectl -n ua-edgetranslator create secret generic ua-edgetranslator-credentials \
         --from-literal=OPCUA_USERNAME='<username>' \
         --from-literal=OPCUA_PASSWORD='<password>' \
         --from-literal=COPILOT_GITHUB_TOKEN='<token>'

     helm install ua-edgetranslator \
         oci://ghcr.io/opcfoundation/charts/ua-edgetranslator \
         --namespace ua-edgetranslator \
         --set credentials.existingSecret=ua-edgetranslator-credentials \
         --set credentials.extraKeys.COPILOT_GITHUB_TOKEN=""
     ```
4. **Check it.** Open the [OPC UA Mappings](#opc-ua-mappings) page and press **Suggest mapping** on a document with unmapped properties. When the agent ran, the summary names the model it ran on, e.g. `GitHub Copilot (claude-sonnet-5.5) suggested mappings for ...`, and the notes contain a line starting with `Copilot:`. Otherwise the first note explains why the heuristic was used, for example that `COPILOT_GITHUB_TOKEN` is not set or that the Copilot CLI was not found. To check the model without running the agent, press **Check** next to `COPILOT_MODEL` on the [Settings](#settings) page: it sends a one-word prompt to GitHub Copilot and shows the model that answered it. The row then shows `In use:` with that model, and after each agent run the model the agent ran on. `COPILOT_MODEL` is only a request: the model is read from the Copilot runtime's usage reports, because when it is unset the Copilot CLI picks its default model only on the first call. The model is also logged (`The GitHub Copilot agent ran on model ...`).

When the agent runs, the Thing's title, description, property names and units, and the names of the loaded OPC UA types, are sent to the GitHub Copilot service. The same configuration also lets the [Assets](#assets) page generate Thing Descriptions; that agent is sent the asset's name, endpoint, manufacturer, model and revision and the example Thing Description of its binding. UA Edge Translator then needs outbound HTTPS access to GitHub. The token is a secret: protect the `settings` volume and the launch profile accordingly.

The Dockerfile downloads the CLI from the public npm registry and verifies it against a pinned SHA-512 checksum. To build behind a firewall, point it at an npm mirror with `--build-arg NPM_REGISTRY=<mirror URL>`. For the Visual Studio **Docker** launch profile, add `<DockerfileBuildArguments>--build-arg NPM_REGISTRY=<mirror URL></DockerfileBuildArguments>` to a `PropertyGroup` in the git-ignored `UAServer/UAEdgeTranslator.csproj.user`. To update the CLI, change `COPILOT_CLI_VERSION` and both `COPILOT_CLI_SHA512_*` build arguments in [UAServer/Dockerfile](UAServer/Dockerfile) and [UA-WoTMapper/Dockerfile](UA-WoTMapper/Dockerfile), which installs the same CLI for the mapper's **Suggest mapping**.

### Certificates

The OPC UA application certificate(s) and trust lists: per-certificate details (subject, issuer, validity period, signature algorithm, key size, serial number and thumbprint) plus the trusted-peer, issuer and rejected stores with their counts and on-disk paths. A banner appears while in provisioning mode. Each rejected certificate has a **Trust** button that moves it from `pki/rejected/certs` to `pki/trusted/certs`, so an untrusted client can be trusted from the dashboard without touching the filesystem; the running server honors the change on the next connection attempt. Conversely, each trusted-peer certificate has a **Delete** button that removes it from `pki/trusted/certs`, revoking that client's trust directly from the dashboard — the change is likewise picked up on the next connection attempt. When the OCPP or the LoRaWAN driver runs with TLS, the page also shows the certificates of [OCPP charge points](#trusting-ocpp-charge-points) and [LoRaWAN gateways](#trusting-lorawan-gateways), with the same buttons and trust lists of their own.

![UA Edge Translator — Certificates page](docs/screenshots/diagnostics-certificates.png)

### Settings

Every environment variable of UA Edge Translator itself, grouped by area, with its description, its effective value and where that value comes from (**Environment**, **Saved** or **Not set**). Variables read by protocol drivers are not listed, as the drivers are independent of the translator, and those for the message brokers are on the [Publishing](#publishing) and [Control](#control) pages. Secrets such as passwords and keys are never shown. Settings that are either on or off have a switch, which is saved as soon as it is flipped; **Edit** changes all others. Both save to `settings/translator-settings.json`; a saved value **takes precedence over the environment variable**, also across restarts, because it is applied to the process environment at startup before anything reads it. Saving an empty value stores the setting as unset, overriding an environment value (not allowed for `OPCUA_USERNAME`, `OPCUA_PASSWORD` and `APP_NAME`). **Reset** removes the saved value and returns to the environment value. Settings that are read on use (for example `IGNORE_PROVISIONING_MODE` or `LICENSE_KEY`) take effect immediately; settings marked **Restart** are only read at startup, and a banner lists those changed since startup. Because the file can hold secrets, it is created readable by the owner only on Linux; protect the `settings` volume accordingly.

![UA Edge Translator — Settings page](docs/screenshots/diagnostics-settings.png)

## Protocol Driver Implementation Specifics

> **Note**: Since BACnet uses UDP messages, BACnet support is limited to running UA Edge Translator natively or with the --net=host argument within a Docker container! The driver implements the [W3C WoT BACnet binding](https://w3c.github.io/wot-binding-templates/bindings/protocols/bacnet/index.html) (`bacnet://{host}[:{port}]/{device-instance}`), including COV subscriptions, command priorities and alarms through Notification Class recipient lists. See [BACnet deployment](ProtocolDrivers/BACNet/README.md).

> **Note**: Network discovery for Rockwell PLCs only works when running UA Edge Translator natively or with the --net=host argument within a Docker container!

> **Note**: The LoRaWAN Network Server is available on port 5000 (not secure) and port 5001 (secure), which need to be mapped to the Docker host for access. If you need a LoRaWAN Gateway, you can use the open-source [Basics Station](https://github.com/lorabasics/basicstation) together with a [LoRaWAN HAT for Raspberry Pi](https://www.waveshare.com/wiki/SX1302_LoRaWAN_Gateway_HAT). The base URI follows the binding's ABNF, `lorawan://<host>/<devEUI>/<uplink|downlink>`, where `<host>` is the network-facing interface and `<devEUI>` is 16 hex digits; forms then use the relative target `uplink`, and the device identity is also declared as the thing-level term `lorav:devEUI`.

> **Note**: A gated LoRaWAN field whose `lorav:presentWhen` condition is not met reads as `null` rather than zero, so "absent from this uplink" stays distinguishable from "present and zero". A gate names its discriminator by event name, or by `lorav:alias` when the two differ.
>
> For the `tlv` and `ctv` layouts, a value is located by scanning the uplink for its `lorav:tag` bytes rather than at a fixed offset, so a device may omit or reorder measurements between uplinks. Declare the tag composition once at thing level with `lorav:tagFields` and give each form its `lorav:tag`, as [Samples/MilesightEM300-TH.td.jsonld](Samples/MilesightEM300-TH.td.jsonld) does. A tag whose length disagrees with `lorav:tagFields` is rejected, since it would otherwise never match and the field would silently never appear. Several values may share one locator: order them with `lorav:slot` and reserve bytes between them with `lorav:padBefore`.
>
> A numeric value is scaled with `lorav:multiplier` (or `lorav:divisor`), then `lorav:addend` is added. `lorav:valueMap` is matched before the addend, and a mapped value gets no addend. A `lorav:derived` transform runs last.

> **Note**: LoRaWAN OTAA keys are never stored in Thing Descriptions. The binding states that root keys "are secrets and MUST NOT be embedded in `base`, `href`, or URI query strings" — they are declared as an `apikey` security scheme (conventionally named `appKey`, plus `nwkKey` for LoRaWAN 1.1.x) and their values injected at runtime. UA Edge Translator reads the key from the environment as `LORAWAN_APPKEY_<devEUI>` (or `LORAWAN_APPKEY` for a single-device deployment), and **rejects** any Thing Description that embeds a key in its base URI.

> **Note**: LoRaWAN Gateway router configurations are plain JSON, not Thing Descriptions. A Basics Station `router_config` message describes the gateway's radio hardware — region, frequency range, data rates and SX1301 channel plan — and has no WoT affordances, so it is not modeled as an asset. Place the `router_config` JSON in the `settings` folder, named either after the gateway's DevEUI (`2CCF67FFFEFB3C8F.json`, 16 hex digits) or after the hardware model (`SX1301EU.json`), the latter serving as the default for any gateway without its own file. See [Samples/SX1301EU.json](Samples/SX1301EU.json) for an EU868 SX1301 example. These files are loaded when the network server starts, so a gateway is answered as soon as it sends its `version` message, without needing an asset to be onboarded first. Any other JSON in the `settings` folder is ignored: files are identified by their `"msgtype": "router_config"` field.

> **Note**: The gateway must run [LoRa Basics Station](https://github.com/lorabasics/basicstation), **not** the legacy Semtech UDP packet forwarder. UA Edge Translator implements the Basics Station LNS protocol over WebSockets; the UDP forwarder's `PUSH_DATA`/`PULL_DATA` datagrams are a different protocol on a different transport and are silently ignored. Build Basics Station for the matching concentrator (`platform=corecell` for SX1302, `platform=rpi` for SX1301) and point `tc.uri` at `ws://<host>:5000` (plaintext, with `DISABLE_TLS` set) or `wss://<host>:5001` (TLS). On port 5001, a gateway needs a client certificate that you trust, see [Trusting LoRaWAN gateways](#trusting-lorawan-gateways). Port 5000 has no authentication, so allow only known gateways to reach it. Note that the gateway's `station.conf` does not carry the radio plan: the channel plan is supplied by this server at runtime through the `router_config` message described above.

> **Note**: The OCPP Central System is available on port 19520 (not secure, only when `DISABLE_TLS` is set) and on port 19521 (secure), which need to be mapped to the Docker host for access. On port 19521, a charge point needs a client certificate that you trust, see [Trusting OCPP charge points](#trusting-ocpp-charge-points).

> **Note**: Since Matter uses Bluetooth LE and mDNS as the underlying network protocols for commissioning, Matter support is limited to running UA Edge Translator natively or with the --network=host argument as well as with the `-v /run/dbus:/run/dbus:ro` argument and, depending on your Linux distro, `--cap-add=NET_ADMIN`, within a Docker container! Also, if you are using the BlueZ stack on Linux, make sure that experimental features are enabled since Matter uses some Bluetooth features that are not enabled by default in this stack.

> **Note**: OPC DA (OLE for Process Control Data Access) is a legacy protocol that relies on COM/DCOM. Its support is limited to running UA Edge Translator natively on Windows on x86 CPUs, and the OPC DA server must be a local (out-of-process) COM server on the same machine as UA Edge Translator (i.e. no DCOM support). The driver implements the [W3C WoT OPC DA binding](https://w3c.github.io/wot-binding-templates/bindings/protocols/opcda/index.html) (`opcda://localhost/{ProgID}/`); `opc.da` Thing Descriptions are still accepted. See [OPC DA deployment](ProtocolDrivers/OPCDA/README.md).

> **Note**: OPC Classic Alarms & Events follows the same native Windows x86 and local-server restrictions as OPC DA. The driver implements the [W3C WoT OPC A&E binding](https://w3c.github.io/wot-binding-templates/bindings/protocols/opcae/index.html) (`opcae://localhost/{ProgID}/`) and maps OPC UA Acknowledge, Enable/Disable and ConditionRefresh onto the A&E server. See [OPC A&E deployment](ProtocolDrivers/OPCAE/README.md) for prerequisites and configuration.

> **Note**: OPC Classic Historical Data Access follows the same native Windows x86 and local-server restrictions as OPC DA. The driver implements the [W3C WoT OPC HDA binding](https://w3c.github.io/wot-binding-templates/bindings/protocols/opchda/index.html) (`opchda://localhost/{ProgID}/`) and exposes the historian's items as historizing OPC UA variables that support HistoryRead (raw, modified, processed and at-time) and HistoryUpdate. See [OPC HDA deployment](ProtocolDrivers/OPCHDA/README.md).

> **Note**: The `base` of an OPC UA asset, and the endpoint it is browsed at, has the format `opc.tcp://{host}[:{port}]`, for example `opc.tcp://192.168.1.10:4840`; without a port the driver connects to port 4840, the default port of OPC UA. When the OPC UA driver browses an OPC UA server (for example the server of a Schneider Electric Modicon M251, a CODESYS-based PLC or a Siemens S7-1500), a variable whose DataType is a structure, or a one-dimensional array of one, becomes a single property instead of one property per member: an `object` property (or an `array` property of `object` items, with `maxItems` from its ArrayDimensions) whose form carries `uav:structureDefinition` instead of `type`. The definition has the `uav:typeName` of the DataType (its browse name without a trailing `Type`, made unique within the browse) and its `uav:fields`, each with a `uav:name`, a `uav:dataType` (`Boolean`, `SByte`, `Byte`, `Int16`, `UInt16`, `Int32`, `UInt32`, `Int64`, `UInt64`, `Float`, `Double`, `String`, `DateTime` or `Enumeration`) or a nested `uav:structureDefinition`, a `uav:valueRank` (-1 for a scalar, 1 for a one-dimensional array) and optionally a `description`. The layout is read from the DataTypeDefinition attribute of the DataType or, for servers that only publish an OPC Binary type dictionary, from the dictionary. The members of such a structure are not browsed into, so they are not exposed a second time. Structures the driver cannot transfer as a whole are browsed into as before: unions, structures with optional fields, fields that are matrices or of another type (for example LocalizedText, NodeId or Variant), and structures nested deeper than 16 levels. A structure is read in one OPC UA Read and returned as a JSON object (an array of structures as an array of JSON objects), with a `DateTime` member as ISO 8601 text and an `Enumeration` member as its Int32 value. In the OPC UA server of the translator, each `uav:typeName` becomes a structure DataType `{typeName}Type` in the namespace of the asset (`http://opcfoundation.org/UA/{assetName}/`), with `DateTime` members as String and `Enumeration` members as Int32, and the property is mapped onto it unless it has a `uav:mapToType`. A write accepts the ExtensionObject of that DataType or a JSON object (or JSON text) with the members to change: it reads the structure from the server first, replaces only the members the value names and writes it back with the encoding of the server's DataType, so omitted members keep their values; an unknown member or a value that does not fit its member is rejected before anything is written. An array of structures is written from a JSON array with one object per element, which also sets the length of the array: each object is merged into the current element at its index in the same way, and elements beyond the current length must name every member. Arrays inside a structure are written as a whole. A one-dimensional array of a built-in type is an `array` property with `items` of its type, read as an array and written from an array or JSON text such as `[3, 4.5]`. The driver now reports UInt16, UInt32, Int64 and UInt64 variables as `xsd:unsignedShort`, `xsd:unsignedInt`, `xsd:long` and `xsd:unsignedLong` instead of `xsd:short` and `xsd:integer`, so values outside the range of those types keep their value. SByte variables (and arrays of them) are reported as `xsd:short`, because the driver reads `xsd:byte` as an unsigned Byte and negative values would not fit; re-browse an asset that was onboarded with an older version so its SByte properties are no longer `xsd:byte`. A write to a numeric variable is converted to the DataType of the variable (for example an `xsd:short` value to an SByte variable), and a value outside its range is rejected before anything is written.

> **Note**: The Aveva PI driver also exposes the PI Data Archive history of its tags through the PI Web API. A tag whose `href` names one stream (`streams/{webId}/value`, as generated by `BrowseAndGenerateTDAsync`, a WebId, an AF attribute path `\\AFServer\Database\Element|Attribute` or a PI point path `\\PIServer\Tag`) becomes an OPC UA variable that supports HistoryRead: raw (`streams/{webId}/recorded`), processed (`streams/{webId}/summary` for `Average`, `TimeAverage`, `Minimum`, `Maximum`, `Range`, `Count`, `PercentGood`, `StandardDeviationSample` and `StandardDeviationPopulation`, and `streams/{webId}/interpolated` for `Interpolative`) and at-time (`streams/{webId}/interpolatedattimes`). PI points and AF attributes with the `PI Point` data reference are historizing and also support HistoryUpdate: insert, replace, insert/replace, delete raw and delete at time are written unbuffered (`bufferOption=DoNotBuffer`) after checking with `recordedattime` whether a value exists at the time. Attributes with another data reference (for example a formula) have read-only history and static attributes have none. Values carry their PI quality: questionable values are Uncertain and system states such as `No Data`, `Shutdown` or `Comm Fail` are Bad with a matching status code. Each call requests at most 10000 values; longer reads continue with OPC UA continuation points. A raw read without an end time ends at the current time (`*`), so future data is not returned. Modified values (the PI audit trail) and the `Total` aggregate are not supported. When the connection is lost, the driver reconnects to the same PI Web API base URL, keeping its scheme, port and path.

> **Note**: For testing the Matter asset interface, you will also need to create a Thread network using an OpenThread Border Router (OTBR). An open-source OTBR is available [here](https://openthread.io/guides/border-router) and runs on a Raspberry Pi equipped with a Thread radio USB dongle; the setup instructions are [here](https://github.com/make2explore/Open-Thread-Border-Router-on-RaspberryPi). If you need a Matter commissioning QR-code scanner/decoder, there is an online one [here](https://zxing.org/w/decode.jspx).

> **Note**: The Modbus RTU interface requires access to a serial port on the host system. When running UA Edge Translator in a Docker container, make sure to map the serial port device into the container using the --device argument, e.g. `--device /dev/ttyUSB1:/dev/ttyUSB1`.

> **Note**: The Beckhoff driver implements the [W3C WoT ADS binding](https://w3c.github.io/wot-binding-templates/bindings/protocols/ads/index.html) (vocabulary `https://www.w3.org/2026/wot/ads`, prefix `adsv`, which a Thing Description declares in its `@context`). The `base` of a Beckhoff asset has the format `ads://{host}[:{tcpPort}][/{amsNetId}:{amsPort}/]`, for example `ads://192.168.178.26/192.168.178.26.1.1:851/`: `{host}` is the IPv4 address or host name of the PLC, `{tcpPort}` the ADS/TCP port (default 48898), `{amsNetId}` the AMS Net ID of the PLC (default `{host}.1.1`, required when `{host}` is a host name) and `{amsPort}` the ADS port of the PLC runtime (default 851, the first TwinCAT 3 runtime). The binding does not name the AMS Net ID of the translator itself: it is taken from the `ADS_SOURCE_AMS_NET_ID` environment variable, or else is the first local IPv4 address followed by `.1.1`; the PLC needs an AMS route to it. TwinCAT accepts the TCP connection of an address it has no route for and closes it at once, which the driver reports as a missing AMS route. When the translator runs in a container, the PLC sees its connections come from the IP address of the container host, not of the container: give the route the host's IP address, and set `ADS_SOURCE_AMS_NET_ID` to the route's AMS Net ID (for example the host's IP address followed by `.1.1`), as the default would be derived from the container's own address. Each form has an `href` that names a symbol (`MAIN.sine`, `GVL.values[3]`; `[`, `]`, `%`, `?`, `#`, `:` and spaces are percent-encoded) or an `{indexGroup}/{indexOffset}` address (`0x4020/4`, `16417/35` for bit 3 of byte 4), the operations in `op`, `contentType` `application/octet-stream` and the ADS data type in `adsv:type`. All 22 binding types are supported: `adsv:BOOL`, `BYTE`, `WORD`, `DWORD`, `LWORD`, `SINT`, `USINT`, `INT`, `UINT`, `DINT`, `UDINT`, `LINT`, `ULINT`, `REAL`, `LREAL`, `STRING` and `WSTRING` (with `adsv:length` in characters, default 80), and `TIME`, `LTIME`, `TOD`, `DATE` and `DT`, which are exposed as ISO 8601 strings (`PT1.5S`, `13:45:30.250`, `2024-05-17`, `2024-05-17T13:45:30`). A one-dimensional array of a non-string type is a property of `type` `array` whose `minItems` and `maxItems` equal the `adsv:elementCount` of its form; it is read and written in one ADS request and a write must supply every element. A structure (TwinCAT DUT) is a property of `type` `object` whose form carries `adsv:structureDefinition` instead of `adsv:type`: its `adsv:typeName`, `adsv:byteSize` and `adsv:fields`, each field with an `adsv:name`, an `adsv:type` or a nested `adsv:structureDefinition`, an `adsv:byteOffset` and optionally `adsv:length` or `adsv:elementCount`; together with `adsv:elementCount` the form transfers an array of structures. A structure is read in one ADS request and exposed in OPC UA as a value of a structured DataType that the driver registers for each `adsv:typeName`; a write reads the structure first and replaces only the members supplied, so padding and omitted members keep their device values. The optional terms `adsv:indexGroup`/`adsv:indexOffset`, `adsv:scale`/`adsv:offset` (numeric types only), `adsv:timeout` (default 5000 ms) and `adsv:pollingTime` (default 1000 ms) are honored. A form with `observeproperty` and `adsv:service` `AddDeviceNotification` is observed with ADS device notifications (`adsv:transmissionMode` `onChange` or `cyclic`, `adsv:cycleTime`, `adsv:maxDelay`) instead of polling; the notifications are deleted on `unobserveproperty` and when the asset disconnects. A form with only `writeproperty` reports the value it last wrote. Forms that break a rule of the binding, or whose `href` resolves to a different device than the `base`, are rejected when the asset is created. Thing Descriptions in the older format (`base` `ads://{localAddress}:{plcAddress}:{amsPort}` and `href` `{symbol}?{byteCount}` with an `xsd:` `type`) are still accepted and mapped onto the binding. See [Samples/cx-257846.td.jsonld](Samples/cx-257846.td.jsonld) and the Thing Model [Samples/Simple PLC.tm.jsonld](Samples/Simple%20PLC.tm.jsonld).

> **Note**: The Beckhoff driver reads and writes variables by handle (`ReadByHandle`/`WriteByHandle`): it gets one handle per symbol on first use, keeps it until the asset disconnects and then releases all handles. Polling is the default and is preferred over device notifications, because a notification moves the polling into the real-time context of the PLC, where many notifications risk cycle overruns. When several variables of a Beckhoff asset are due in the same poll cycle, or one OPC UA Write sends several values to it, the driver transfers them with ADS sum commands, as the TwinCAT OPC UA Server does: one `ADSIGRP_SUMUP_READWRITE` (`0xF082`) gets all missing handles, one `ADSIGRP_SUMUP_READ` (`0xF080`) reads all values, one `ADSIGRP_SUMUP_WRITE` (`0xF081`) writes them or releases the handles. A sum command carries at most 500 sub-requests and 64 KiB; larger batches are split. Polls that arrive while a request is in flight are bundled into the next sum read as well. A variable the PLC rejects fails on its own, without failing the others or the connection. A device that refuses sum commands, such as some TwinCAT 2 controllers, is served one variable at a time. Device notifications are limited to 500 per asset (TwinCAT allows about 500 per connection); further forms that ask for `AddDeviceNotification`, and forms the PLC has no notification handle left for, are polled instead, with a log warning. While notifications are in use, the driver reads the symbol version of the PLC (`ADSIGRP_SYM_VERSION`) at most once per second: when the PLC program is downloaded again, it deletes the notifications and handles of the old program and registers each form anew on its next read; this check also notices a PLC that stopped answering. A handle that turns stale is refreshed and the request retried once.

> **Note**: The Beckhoff driver also implements `BrowseAndGenerateTDAsync`, so a running PLC can be onboarded without a Thing Description: call `CreateAssetForEndpoint` with an `ads://{host}[:{tcpPort}][/{amsNetId}:{amsPort}/]` endpoint, for example `ads://192.168.178.26`. The translator then connects over the AMS route and uploads the PLC's symbol table (`ADSIGRP_SYM_UPLOADINFO2` / `ADSIGRP_SYM_UPLOAD`). It also uploads the data type table (`ADSIGRP_SYM_DT_UPLOAD`) for the layout of structures. Each symbol of an elementary type, each structure and each one-dimensional array of a non-string elementary type or of structures becomes a read-only, observable property with a binding form, using the same type mapping as the [`.tmc` import](#beckhoff-twincat--exporting-a-tmc-file). Multi-dimensional arrays, arrays of strings and pointers are skipped with a log warning, as are structure members the binding cannot describe (bit members, pointers, references, multi-dimensional arrays); if the data type table cannot be read, structures are skipped. The driver does not implement network discovery, so a Beckhoff PLC is not listed by `DiscoverAssets`.

> **Note**: The Mitsubishi driver implements the [W3C WoT MC Protocol binding](https://w3c.github.io/wot-binding-templates/bindings/protocols/mc/index.html) (vocabulary `https://www.w3.org/2026/wot/mc`, prefix `mcv`, which a Thing Description declares in its `@context`) with its own MC protocol client. The `base` of a Mitsubishi asset has the format `mc://{host}:{port}[/{network},{station}/]`, for example `mc://192.168.3.39:5007/0,255/`: `{host}` is the IPv4 address or host name of the PLC, `{port}` (required) the MC protocol TCP port configured in the PLC, `{network}` the network number (0-239, default 0) and `{station}` the station number (1-120, or 255 for the connected station, the default). The Thing-level terms `mcv:series` (`iQ-R`, `iQ-L`, `iQ-F`, `Q`, `L` or `QnA`, default `Q`), `mcv:frame` (`3E` or `4E`, default `3E`; only `3E` on iQ-F), `mcv:dataCode` (`binary`, `ascii` or, on iQ-F only, `asciiOctal` for the setting ASCII code (X, Y OCT); default `binary`), `mcv:ioNumber` (default `0x03FF`) and `mcv:moduleStation` (default 0) must match the PLC's settings. Each form has an `href` of the format `./{device}{number}:{type}[({length})]`, for example `./D100:REAL` (a REAL in D100/D101), `./W1A0:DINT`, `./X1F:BOOL` or `./D300:STRING(15)`, the operations in `op`, `contentType` `application/octet-stream` and the data type in `mcv:type`. The supported bit devices are `X Y M L F V B S SM SB DX DY TS TC STS STC CS CC`, and the supported word devices are `D W R ZR SD SW TN STN CN Z` (`ZR` not on iQ-F, which does not have it); device numbers in the `href` are hexadecimal for `X`, `Y`, `B`, `W`, `SB`, `SW`, `DX` and `DY` (octal for `X` and `Y` on iQ-F) and decimal for all other devices. In ASCII code, the device numbers of `ZR` are sent in hexadecimal and those of `X` and `Y` on iQ-F in hexadecimal with `ascii` and in octal with `asciiOctal`. All 12 binding types are supported: `mcv:BOOL` (bit devices only, read and written bit-wise), `WORD`, `INT`, `UINT`, `DWORD`, `DINT`, `UDINT`, `REAL`, `LREAL`, `STRING` (Shift_JIS, `mcv:length` in bytes) and `WSTRING` (UTF-16, `mcv:length` in code units), and `TIME`, which is exposed as an ISO 8601 duration (`PT1.5S`). Multi-word values are transferred least significant word first and a value on a bit device occupies 16 bits per word; a value must fit in one Batch Read or Batch Write request, which transfers at most 960 words and 7168 bits in binary code and 3584 bits in ASCII code on iQ-R, iQ-L, Q and L, 960 words and 3584 bits in binary code and 480 words and 1792 bits in ASCII code on iQ-F, and 480 words and 3584 bits in binary code and 1792 bits in ASCII code on QnA. A form with `mcv:elementCount` transfers a one-dimensional array of consecutive devices as a whole, for example `./D400:REAL` with `mcv:elementCount` 10 for D400 to D419, on an `array` property whose `minItems`/`maxItems` equal the element count; `mcv:BOOL` arrays are transferred bit-wise, strings have the stride of their `mcv:length`, `mcv:scale`/`mcv:offset` apply to each element and a write must supply every element. A form with `mcv:structureDefinition` instead of `mcv:type` (`mcv:typeName`, `mcv:wordSize` and `mcv:fields` with `mcv:name`, `mcv:type` or a nested `mcv:structureDefinition`, `mcv:wordOffset`, `mcv:bitOffset` for `BOOL` members, `mcv:length` for strings and `mcv:elementCount`) transfers a structure label assigned to devices in one request, for example `./D2000`; its `object` property is exposed as an OPC UA structured DataType, one per `mcv:typeName`, and a write reads the structure first so that members missing from the value and unused words and bits are kept. The optional terms `mcv:device`/`mcv:deviceNumber` (which must agree with the `href`), `mcv:service` (`BatchRead` or `BatchWrite`), `mcv:scale`/`mcv:offset` (numeric types only), `mcv:timeout` (default 5000 ms, sent as the monitoring timer) and `mcv:pollingTime` (default 1000 ms) are honored; `observeproperty` is realized by polling. Forms that break a rule of the binding, or whose `href` resolves to a different PLC than the `base`, are rejected when the asset is created. Thing Descriptions in the older format (`base` `mcp://{host}:{port}` and `href` `{device}{number}[?{byteCount}]` with an `xsd:` `type`) are still accepted and mapped onto the binding (`xsd:float` to `REAL` or `LREAL`, `xsd:integer` to `INT` or `DINT`, `xsd:boolean` to `BOOL` and `xsd:string` to `STRING`), with the former retentive timer names `SS`, `SC` and `SN` read as `STS`, `STC` and `STN`; `xsd:boolean` forms on word devices are rejected. Thing Descriptions written for the drafts of the binding, with the scheme `mcp`, the prefix `mcpv` and the vocabulary `https://www.w3.org/2026/wot/mcp`, are still accepted as well: `mcp://` is read as `mc://` and every `mcpv:` term as its `mcv:` counterpart. The driver implements neither network discovery nor browsing: `BrowseAndGenerateTDAsync` throws `NotImplementedException` after checking the endpoint, so provide a Thing Description. See [Samples/Mitsubishi_MC_PLC.td.jsonld](Samples/Mitsubishi_MC_PLC.td.jsonld).

> **Note**: Like the Beckhoff driver, the Siemens, Rockwell, Mitsubishi, Modbus TCP and Modbus RTU drivers implement `IBatchAsset`, so all tags of an asset that are due in the same poll cycle, and all values one OPC UA Write sends to it, are transferred with as few requests as the protocol allows. In every driver, a tag the device rejects fails on its own without failing the others, and only a lost connection or a timeout fails the whole batch and reconnects the asset.

> **Note**: The SNMP driver talks SNMPv3 only (the user-based security model of RFC 3414, with the AES privacy of RFC 3826 and the SHA-2 authentication of RFC 7860); SNMPv1 and SNMPv2c community strings are not supported. W3C has not published an SNMP binding, so the driver defines its own (vocabulary `https://www.w3.org/2026/wot/snmp`, prefix `snmpv`, which a Thing Description declares in its `@context`). The `base` of an SNMP asset has the format `snmp://{host}[:{port}]`, for example `snmp://192.168.1.20:161` (default port 161), and each form has an `href` naming the object instance by its numeric OID, for example `1.3.6.1.2.1.1.3.0` (sysUpTime.0), optionally with a leading `/` or `./`, or as an absolute `snmp://{host}[:{port}]/{oid}` that must name the same agent as the `base`. A form may give the SMIv2 syntax in `snmpv:type` (`Integer32`, `OctetString`, `ObjectIdentifier`, `IpAddress`, `Counter32`, `Gauge32`/`Unsigned32`, `TimeTicks`, `Counter64` or `Opaque`); without it, the syntax is taken from the agent's first answer, and a write is sent with the syntax the agent returned for the object. Values are mapped to the form's `type` (`xsd:` types): `TimeTicks` as an `xsd:duration`, an 8- or 11-byte `DateAndTime` octet string as an `xsd:dateTime`, a `TruthValue` (1/2) as an `xsd:boolean`, and binary octet strings as hex. `Counter32`, `Counter64` and `Opaque` objects are read-only, and a form with `writeproperty` on them, or on a `readOnly` property, is rejected when the asset is created. The thing-level terms `snmpv:userName`, `snmpv:authProtocol` (`MD5`, `SHA1`, `SHA256`, `SHA384` or `SHA512`), `snmpv:privProtocol` (`DES`, `3DES`, `AES128`, `AES192` or `AES256`), `snmpv:contextName`, `snmpv:timeout` (default 5000 ms), `snmpv:retries` (default 1) and `snmpv:maxVarBinds` (default 32) override the environment variables `SNMP_USERNAME`, `SNMP_AUTH_PROTOCOL`, `SNMP_PRIV_PROTOCOL` and `SNMP_CONTEXT_NAME`. The passphrases are secrets and are only read from `SNMP_AUTH_PASSWORD` and `SNMP_PRIV_PASSWORD` (at least 8 characters each, as RFC 3414 requires); a Thing Description that contains a passphrase term is rejected. The security level follows from the settings: `noAuthNoPriv` without an authentication protocol, `authNoPriv` without a privacy protocol, otherwise `authPriv`; privacy requires authentication. MD5, SHA1, DES and 3DES are deprecated and only meant for older agents; prefer SHA256 with AES128 or stronger. The driver discovers the agent's engine ID, boots and time once and again after 100 seconds or when the agent reports `notInTimeWindow` or `unknownEngineID`, so an agent that restarted is reached again without reconnecting. A wrong user name, passphrase or protocol fails the connection with the agent's report (for example `wrongDigests` or `decryptionErrors`). The asset implements `IBatchAsset`: all OIDs due in the same poll cycle are read with one `GetRequest` per `snmpv:maxVarBinds` OIDs, and all values of one OPC UA Write are set with one `SetRequest`; if the agent rejects a request (`noSuchName`, `tooBig`, `notWritable`, `wrongType`, ...), the OIDs are retried one at a time so only the failing ones fail. An action is mapped onto a `SetRequest` of the action's input to the form's `href`, or, without an input, of the `snmpv:value` in its form, so for example `ifAdminStatus` can be set to `down(2)` with one method call. `DiscoverAssets` sends an SNMPv3 engine discovery request, which needs no credentials, to UDP port 161 of the broadcast address of every IPv4 network interface and lists each agent that answers as `snmp://{address}:161`. `BrowseAndGenerateTDAsync` (and `CreateAssetForEndpoint`) walks the agent with `GetBulkRequest`: an endpoint with an OID path such as `snmp://192.168.1.20/1.3.6.1.4.1.9` makes one read-only property per object instance under that OID, while an endpoint without one makes the `system` group and the `ifDescr`, `ifOperStatus`, `ifInOctets` and `ifOutOctets` columns of the interfaces table. Since SNMP uses UDP, discovery uses broadcast. Discovery is limited to running UA Edge Translator natively or with the --net=host argument within a Docker container. See [Samples/SNMPv3_Device.td.jsonld](Samples/SNMPv3_Device.td.jsonld).

> **Note**: Batch reads and writes:
> * **Siemens**: S7Comm multi-variable requests (Read Var and Write Var with up to 20 items), packed so that both the request and the response fit the negotiated PDU size; an item larger than the PDU is transferred on its own. A CPU that refuses multi-variable requests is served one item at a time until the next connect.
> * **Rockwell**: forms that name the same tag (and element count) are read once and decoded for each form, and the distinct tags are read concurrently, so that libplctag packs the requests into CIP Multiple Service Packets. Writes to members of the same tag are serialized, each tag is read, modified and written once for all its members, and the tags stay open between batches.
> * **Mitsubishi**: Multiple Block Batch Read (`0406`) reads up to 120 blocks with 960 points (480 on QnA and in ASCII code on iQ-F) in one request, where the `mcv:BOOL` values of a bit device share the 16-bit words of their block. Values of word types are written with Multiple Block Batch Write (`1406`, 120 blocks, 960 points including four points per block) and `mcv:BOOL` values with Random Write in bit units (`1402`, 188 bits). Structures, which are written over the words the PLC holds, and the contacts and coils of timers and counters (`TS TC STS STC CS CC`) use Batch Read and Batch Write. A PLC that answers a multiple block or random command with end code `C059` (not supported) is served one tag at a time until the next connect; a tag the PLC rejects in a batch is transferred on its own from then on.
> * **Modbus TCP and RTU**: tags of the same unit and data table whose address ranges touch or overlap are coalesced into one request, up to 125 registers or 2000 bits per read (FC 1 to 4) and 123 registers or 1968 coils per write (FC 15 and 16). When a coalesced block fails with a Modbus exception, for example because of an unmapped register between two tags, its tags are retried one by one.

> **Note**: The IEC61850 driver is an MMS client built on [libiec61850](https://github.com/mz-automation/libiec61850) v1.6.0. The `base` of an IEC61850 asset has the format `iec61850://{host}[:{port}]`, for example `iec61850://192.168.1.20` (`{port}` defaults to 102; IPv6 addresses need brackets). Each form has an `href` that names a data attribute by its object reference and functional constraint, `{LD}/{LN}.{DO}.{DA}?fc={FC}` or `{LD}/{LN}.{DO}.{DA}[{FC}]`, for example `simpleIOGenericIO/GGIO1.AnIn1.mag.f?fc=MX`; an `href` without a functional constraint uses `SP`, as before, and an invalid `href` is rejected when the asset is created. The form `type` (`Float`, `Double`, `Boolean`, `Integer`, `Long`, `UnsignedShort`, `String`, `DateTime`, ...) selects how the driver decodes the attribute; the OPC UA data type of the variable follows from the property (see [OPC UA data types of properties](#opc-ua-data-types-of-properties)). A write reads the attribute first and sends the value with the MMS type and float width the server reported. `BrowseAndGenerateTDAsync` walks the logical devices, logical nodes and data objects of the server and generates a property for each basic data attribute with the functional constraint `ST` or `MX` (read-only) or `SP` (writable); configuration, description and control-block attributes are left out. The driver does not implement network discovery. The native library ships with the driver under `runtimes/{rid}/native` for Linux x64 and ARM64 and for Windows x64, x86 and ARM64, and the driver loads the one that matches the process. It is built without TLS (mbedtls), and the Windows builds also lack GOOSE and Sampled Values, which the driver does not use. [ProtocolDrivers/IEC61850/native/build-native.ps1](ProtocolDrivers/IEC61850/native/build-native.ps1) rebuilds all five libraries reproducibly in containers, with `wslc` or Docker (GCC on Debian bookworm for Linux, llvm-mingw for Windows, so no Visual C++ runtime is needed). The build applies [libiec61850-connect-state-race.patch](ProtocolDrivers/IEC61850/native/libiec61850-connect-state-race.patch). It fixes a race in libiec61850 that could leave a freshly connected client in the `CONNECTING` state, so its first requests failed with a lost connection. libiec61850 and its C# wrapper in `ProtocolDrivers/IEC61850/IEC61850forCSharp` are licensed under the GPLv3.

> **Note**: The KNX driver implements a draft KNX protocol binding for W3C WoT (vocabulary `https://www.w3.org/2026/wot/knx`, prefix `knxv`, which a Thing Description declares in its `@context`; the W3C has not published a KNX binding yet, so the vocabulary may still change) with its own KNXnet/IP client. The `base` of a KNX asset has the format `knx://{host}[:{port}]/`, for example `knx://192.168.1.10:3671/`: `{host}` is the IPv4 address or host name of a KNXnet/IP interface or router and `{port}` its UDP port (default 3671). With a unicast `{host}` the driver opens a tunneling connection on the link layer, uses the individual address the interface assigns, checks the connection every 60 seconds and reconnects when the interface stops answering. With a multicast `{host}`, normally the KNXnet/IP routing group `224.0.23.12`, it joins that group instead, sends with the Thing-level `knxv:individualAddress` (default `15.15.255`) and pauses when a router reports `ROUTING_BUSY`. The Thing-level `knxv:timeout` (1 to 60000 ms, default 3000) limits how long a read waits for its response and a write for its confirmation. Each property has exactly one form. Its `href` is a group address in the three-level (`1/2/3`), two-level (`1/515`) or free (`2563`) notation, either relative to the `base` (`./1/2/3`) or absolute (`knx://192.168.1.10:3671/1/2/3`). The form also has the operations in `op` (`readproperty`, `writeproperty` and `observeproperty`), `contentType` `application/octet-stream` and the datapoint type in `knxv:dpt`, written as `9.001`, `9`, `DPT-9` or as the ETS identifier `DPST-9-1`. When a device reports its state on a different group address than the one it is switched on, as most switch and dimmer actuators do, the form names the state address in `knxv:statusAddress`: reads use it, writes use the `href`. The supported datapoint types and the property `type` each needs are:
>
> * `boolean`: DPT 1.
> * `integer`: DPT 2 and 3 (the raw control and value bits), 5 (except 5.001 and 5.003), 6, 7, 8 (except 8.010), 12, 13, 17, 18, 20, 29 and 232 (232.600 as `0xRRGGBB`, which may also be written as `#RRGGBB`). A `number` property is accepted for all of them as well.
> * `number`: DPT 5.001 (0 to 100 %), 5.003 (0 to 360 °), 8.010, 9 (the KNX 2-byte float) and 14.
> * `string`: DPT 4 (one character), 10 (`HH:mm:ss`), 11 (`yyyy-MM-dd`) and 16 (up to 14 characters).
>
> Values that do not fit their datapoint type are rejected. KNX devices send their changes on the bus themselves, and the bus runs at only 9600 bit/s, so the driver does not poll the devices. Instead it keeps the last value of every group telegram it receives, and a read returns that value. It sends a `GroupValue_Read` only when no value has been received for the address yet, or when the value is older than the form's `knxv:maxAge` (at least 1000 ms; without it a received value never expires). An address that does not answer is asked again at most once a minute, or once per `knxv:maxAge` if that is shorter, and reads `WaitingForInitialData` until it answers. `knxv:pollingTime` (at least 100 ms, default 1000 ms) only sets how often the OPC UA variable is updated from the received values. A write sends a `GroupValue_Write` to the `href`. Over tunneling the write completes only when the interface confirms with `L_Data.con` that the telegram went out on the bus, and a negative or missing confirmation fails the write. Routing has no confirmation. The asset implements `IBatchAsset`: the read requests of all due addresses are sent back to back and their responses are awaited together, while writes are sent one after the other, because KNX has no service that writes several group addresses. The binding maps no actions. `DiscoverAssets` sends a KNXnet/IP search request to `224.0.23.12` on every network interface that supports multicast, and lists each interface or router that answers as `knx://{address}:{port}/`. KNX devices cannot be asked for their group addresses, so `BrowseAndGenerateTDAsync` throws `NotImplementedException` after checking the endpoint, and `CreateAssetForEndpoint` returns `BadNotImplemented`; provide a Thing Description with the properties from the group address list of the ETS project, or [generate one](#assets) on the dashboard. Forms that break a rule of the binding, or whose `href` resolves to a different endpoint than the `base`, are rejected when the asset is created. Since KNXnet/IP uses UDP, and routing and discovery use multicast, KNX support is limited to running UA Edge Translator natively or with the --net=host argument within a Docker container. See [Samples/KNX_Building.td.jsonld](Samples/KNX_Building.td.jsonld).

> **Note**: Modbus TCP and Modbus RTU forms follow the [W3C WoT Modbus binding](https://w3c.github.io/wot-binding-templates/bindings/protocols/modbus/index.html) for the byte and word order of multi-register values: `modv:mostSignificantByte: true` puts the most significant byte of each register first, and `modv:mostSignificantWord: true` puts the most significant register first (`false` means the registers are word-swapped). As in the binding, both terms default to `true`, so a form without either reads big-endian (ABCD) values, and a form that sets only one of them gets `true` for the other. Earlier builds treated a missing `modv:mostSignificantByte` as `false` and let a missing `modv:mostSignificantWord` follow the byte order, so a form with neither term read DCBA and a form with only `modv:mostSignificantByte: false` read DCBA instead of BADC; add `modv:mostSignificantByte: false, modv:mostSignificantWord: false` to such forms to keep that order. Earlier builds also word-swapped the registers when `modv:mostSignificantWord` was `true`; Thing Descriptions written for that behavior need `modv:mostSignificantWord: false` instead.

> **Note**: The `modv:type` of a Modbus form sets the width of the value, and the `?quantity=` of its `href` must match it for holding and input registers: `xsd:byte`, `xsd:short` and `xsd:unsignedShort` occupy 1 register, `xsd:integer`, `xsd:unsignedInt` and `xsd:float` 2 registers, and `xsd:long`, `xsd:unsignedLong` and `xsd:double` 4 registers (`xsd:boolean` and `xsd:string` take any quantity). A form whose quantity does not match its type is rejected when the asset is created. Device manuals often call 32-bit values "long" or "unsigned long" (for example the SENTRON PAC4200 status and counter registers): declare these as `xsd:integer` or `xsd:unsignedInt`, as `xsd:long` and `xsd:unsignedLong` are 64-bit.

> **Note**: `modv:multiplier` scales a Modbus reading; without it the multiplier is 1, and a multiplier of 0 is rejected. A write divides the value by the multiplier and rounds the result to the nearest value of an integer `modv:type` (halves away from zero), so writing `23.46` with a multiplier of `0.1` sends 235. `modv:multiplier` applies to each element of an array and must not be combined with `modv:structureDefinition`. The driver returns the following types, which are then converted to the DataType of the OPC UA variable (see [OPC UA data types of properties](#opc-ua-data-types-of-properties)); use `type` `number` for a value scaled by a fractional multiplier, as it is rounded on an `integer` property. 8- and 16-bit values and `xsd:float` are returned as Float. 32- and 64-bit integers (`xsd:integer`, `xsd:unsignedInt`, `xsd:long`, `xsd:unsignedLong`, e.g. energy counters) are returned exactly as Int32, UInt32, Int64 or UInt64 when the multiplier is 1, and as Double when it scales them, so no count is lost above 2^24 as it would in a Float. The scaling uses the multiplier as written in the Thing Description (`0.1`, not its 32-bit approximation `0.100000001`), also for `xsd:double`. A Double holds every count up to 2^53; a scaled 64-bit reading beyond that is reported with the status `Uncertain` instead of `Good`.

> **Note**: A Modbus form with `modv:elementCount` transfers a one-dimensional array of consecutive values in one request, on a property of `type` `array` whose `minItems`/`maxItems` equal the element count. Register arrays take any numeric `modv:type` (the `?quantity=` is the element count times the registers of one element, each element decoded like a single value, including `modv:multiplier`), and coil and discrete input arrays are `xsd:boolean` with one bit per element; a write must supply every element. A form with `modv:structureDefinition` instead of `modv:type` maps a PLC structure onto consecutive holding or input registers: `modv:typeName`, `modv:byteSize` (including padding) and `modv:fields`, each field with a `modv:name`, a `modv:type` (`xsd:boolean`, `xsd:byte`, `xsd:unsignedByte`, `xsd:short`, `xsd:unsignedShort`, `xsd:int`/`xsd:integer`, `xsd:unsignedInt`, `xsd:long`, `xsd:unsignedLong`, `xsd:float`, `xsd:double` or `xsd:string`, each at its natural width; an `xsd:boolean` is one byte) or a nested `modv:structureDefinition`, a `modv:byteOffset`, `modv:length` for strings (bytes including the terminating NUL, Latin-1) and optionally `modv:elementCount` and a `description`. Fields must not overlap. With `modv:elementCount` the form transfers an array of structures, `modv:byteSize` apart. The structure is a block of memory whose bytes fill the registers in order: `modv:mostSignificantByte` and `modv:mostSignificantWord` decide whether the bytes of each register are swapped and whether multi-byte members are little endian, so a controller that stores 32-bit values low word first (`true`/`false`, CDAB) has little-endian members with its first byte in the low byte of the first register. The `?quantity=` must equal the registers the value spans, at most one request: 125 input registers or 2000 discrete inputs, and 123 holding registers or 1968 coils, the limits of a write. A form whose `op` lists neither `writeproperty` nor `invokeaction` only reads, so it may span the read limits of 125 holding registers or 2000 coils; a form without `op` is held to the write limits. Each `modv:typeName` becomes an OPC UA structure DataType `{typeName}Type` in the namespace of the asset (`http://opcfoundation.org/UA/{assetName}/`), with its Default Binary encoding and an entry in the OPC Binary type dictionary, and the property is mapped onto it unless it has a `uav:mapToType`; fields become Boolean, SByte, Byte, Int16, UInt16, Int32, UInt32, Int64, UInt64, Float, Double or String (with its maximum length), arrays one-dimensional and nested structures their own DataType. A write accepts the ExtensionObject of that DataType, its binary body, or a JSON object (or JSON text) with the members to change: it reads the holding registers first and replaces only the members the value names, so padding and omitted members keep their device values; arrays inside it are written as a whole and a string longer than its `modv:length` minus 1 is rejected. Composite values are read and written with their own requests, never merged with neighboring values into a batch write.

> **Note**: The `base` of a Modbus TCP asset has the format `modbus+tcp://{host}[:{port}][/{unitID}]`, for example `modbus+tcp://192.168.1.10:502/1`. `{host}` is an IPv4 address, a bracketed IPv6 address or a host name. The port defaults to `502` and the unit ID (0-255) to `1`, so `modbus+tcp://192.168.1.10` is the same as `modbus+tcp://192.168.1.10:502/1`.

> **Note**: Avoid `--privileged` in production deployments — it disables the user namespace, capability set, and seccomp/AppArmor confinement that the rest of the hardening relies on.

### Trusting OCPP charge points

On the secure port 19521, a charge point must present a client certificate (OCPP security profile 3). It is accepted only if both of these apply:

1. **The certificate is trusted.** It is within its validity period and is either trusted itself or issued by a trusted CA. A certificate of a trusted CA is also refused if the CA revoked it, or if its extended key usage excludes client authentication.
1. **The name matches.** The common name (CN) of the certificate is the charge point ID, which is the last part of the URL the charge point connects to. Otherwise a charge point could pose as another one and take over its connection.

These certificates are kept apart from those of OPC UA clients, in `pki/ocpp`:

| Folder | Content |
|---|---|
| `trusted/certs` | Certificates of individual charge points. A certificate in this folder is never used as a CA. |
| `issuer/certs` | CAs, such as the one of the charge point vendor. **Every** certificate a CA in this folder issued is accepted. |
| `issuer/crl` | Certificate revocation lists (CRLs) of these CAs, optional. Lists are not downloaded, and an outdated list is still used, so replace them regularly. If a list cannot be read, no certificate issued by a CA is accepted. |
| `rejected/certs` | The latest 50 certificates that were refused because they are not trusted. |

Certificates can be in DER or PEM format, with the file extension `.der`, `.crt`, `.cer` or `.pem`. Changes apply to the next connection without a restart. They do not close a connection that is already open.

To trust a single charge point, let it connect once. Its certificate then appears under **OCPP charge points** on the [Certificates](#certificates) page. Compare the thumbprint with the one of the charge point, as anybody can send a certificate with any name, and select **Trust**.

If the certificate of a charge point has another name, such as its serial number, map the charge point ID to that name in `settings/ocpp-certificate-names.json`. Only the mapped name is then accepted for this ID:

```json
{
  "CP-Garage-1": "SN00012345"
}
```

> **Upgrading**: Earlier versions accepted any client certificate. After the upgrade, charge points on port 19521 are refused until you trust their certificate or their CA. To avoid an interruption, set `OCPP_ALLOW_UNTRUSTED_CERTIFICATES=1` before you upgrade. Charge points then stay connected, while their certificates are listed as rejected and wrong names are written to the log. Trust the certificates, map the names, and then remove the setting.

### Trusting LoRaWAN gateways

On the secure port 5001, a gateway must present a client certificate. The rules are the same as for [OCPP charge points](#trusting-ocpp-charge-points): the certificate must be trusted, or issued by a trusted CA, and its common name (CN) must be the EUI of the gateway, such as `2CCF67FFFE005678`. The folders are the same too, but in `pki/lorawan`.

To set up a gateway that runs LoRa Basics Station:

1. Create a certificate and its private key, with the EUI of the gateway as the common name:

   ```shell
   openssl req -x509 -newkey rsa:2048 -nodes -sha256 -days 3650 -subj "/CN=2CCF67FFFE005678" -keyout tc.key -out tc.crt
   ```

1. Copy `tc.crt` and `tc.key` to the configuration folder of the gateway. Keep the private key `tc.key` secret.
1. Copy `pki/own/private/UAEdgeTranslator-with-san.pem`, the public certificate of the LoRaWAN Network Server, to the same folder as `tc.trust`. UA Edge Translator creates it when the driver first starts with TLS. Do not copy the `.pfx` file next to it, which contains the private key of the server. The certificate is valid for 12 months. To renew it, delete both files, restart UA Edge Translator and copy the new `.pem` file to the gateways.
1. Set `tc.uri` to `wss://UAEdgeTranslator:5001`, and make that name resolve to the address of UA Edge Translator, for example in the `hosts` file of the gateway. It is the only name in the server certificate. To use another name or an IP address, set `"TLS_SNI": false` in the `station_conf` section of `station.conf`, which turns off the check of the name.
1. Let the gateway connect once. Its certificate then appears under **LoRaWAN gateways** on the [Certificates](#certificates) page. Compare the thumbprint with the output of `openssl x509 -in tc.crt -noout -fingerprint -sha1`, and select **Trust**. Instead, you can also copy `tc.crt` to `pki/lorawan/trusted/certs`, with a different file name for each gateway.

If the certificate of a gateway has another name, map the EUI to that name in `settings/lorawan-certificate-names.json`:

```json
{
  "2CCF67FFFE005678": "gateway-roof"
}
```

> **Upgrading**: Earlier versions accepted gateways without a certificate. After the upgrade, gateways on port 5001 are refused until they have a certificate that you trust. To avoid an interruption, set `LORAWAN_ALLOW_UNTRUSTED_CERTIFICATES=1` before you upgrade. Gateways then stay connected, and the log names each one that has no certificate or a wrong name. Set up a certificate for each gateway as described above, and then remove the setting.

## How to build your own Protocol Driver

UA Edge Translator loads protocol drivers as DLLs from the `/app/drivers` folder at runtime.

The following will get you to a state you can modify with your own driver and WoT files.

1) Publish the HttpClient driver. This will copy the httpclient.dll and its debug file into the "drivers" folder under "UAServer"

2) Copy the WoT File "SimpleHTTPClient.td.jsonld" into the "settings" folder under "UAServer"

3) Load the UA-EdgeTranslator project and run it.

4) Connect to the OPC UA server of the UA-EdgeTranslator using your favorite OPC UA Client (e.g. UaExpert).

You must specify the credentials to connect to UA-EdgeTranslator in the launchSettings.json file under "Properties" of the UA-EdgeTranslator project:
```
"OPCUA_USERNAME": "REPLACE_ME",
"OPCUA_PASSWORD": "REPLACE_ME",
```

To test your setup before provisioning the UA-EdgeTranslator with the proper certificates you can also set this in the launchSettings.json:
```
"IGNORE_PROVISIONING_MODE": "1"
```

Once connected, you will see the OPC UA address space with a node called "WoTAssetConnectionManagement"

5) Open this node and you will find another node called "SimpleHTTPClient.td"

In this branch you will find a variable "IPAddress" that was defined in the "SimpleHTTPClient.td.jsonld". The variable is read every 60 seconds, although it probably does not change since it just calls a service on the internet determining your external IP address.

For more details on the Web of Things file format and description see https://www.w3.org/TR/wot-thing-description-2.0/

To build your own protocol driver, create a new .NET 11 Class Library project and add a project reference to the UA-EdgeTranslator, making sure that only the protocol driver DLL is published:
```
<ItemGroup>
  <ProjectReference Include="..\..\UAServer\UAEdgeTranslator.csproj">
    <Private>false</Private>
    <ExcludeAssets>runtime</ExcludeAssets>
  </ProjectReference>
</ItemGroup>
```
Then implement the IProtocolDriver and IAsset interfaces and publish your project into the `..\..\UAServer\drivers\<yourdrivername>` folder and restart UA Edge Translator to load your new protocol driver.

If your protocol cannot list the data points of an asset, throw `NotImplementedException` from `BrowseAndGenerateTDAsync` (with a message saying why) instead of returning an empty Thing Description. `CreateAssetForEndpoint` then returns `BadNotImplemented` and creates no asset, and the dashboard offers to [generate the Thing Description](#assets) with GitHub Copilot. Add a sample Thing Description of your binding to `Samples/` and embed it in `UAServer/UAEdgeTranslator.csproj` as `BindingExamples.<scheme>.td.jsonld` (with `Link="CopilotSamples\<file>"`, so it is listed with the other examples), so the agent follows your binding's forms.

### Optional asset and driver interfaces

`IProtocolDriver` and `IAsset` are all a driver needs. To unlock more host features, a driver can also implement the optional interfaces in `Opc.Ua.Edge.Translator.Interfaces`. The host detects them with a type check at runtime, so drivers that do not implement them keep working unchanged.

| Interface | Implemented on | What UA Edge Translator does with it | In-tree implementers |
| --- | --- | --- | --- |
| `IBatchAsset` | asset | Reads all tags of an asset that are due in the same poll cycle with one call, and hands all writes to one asset from one OPC UA Write request over in one call | Beckhoff, Siemens, Rockwell, Mitsubishi, Modbus TCP, Modbus RTU, KNX, SNMP |
| `IObservableAsset` | asset | Applies the tag values the driver pushes (e.g. change-of-value notifications) to the OPC UA variables as they arrive instead of at the next poll, and forwards them to WoT Connectivity `observeproperty` subscriptions | BACnet |
| `IEventingAsset` | asset | Adds an `Alarms` event notifier under the asset and raises the driver's alarms as OPC UA events | BACnet, OPC AE |
| `IConditionAsset` | asset | Like `IEventingAsset`, and also maps the OPC UA Acknowledge, Enable/Disable and ConditionRefresh methods onto the driver | BACnet, OPC AE |
| `IHistoricalAsset` | asset | Serves OPC UA HistoryRead and HistoryUpdate for the asset's variables | PI, OPC HDA |
| `IProtocolDriverSchemeAliases` | driver | Also routes Thing Descriptions that use legacy URI schemes to the driver | OPC DA, OPC AE, Mitsubishi |
| `IProtocolDriver.RegisterStructureTypes` (default interface method) | driver | Lets the driver register structured OPC UA DataTypes before the asset's variables are created | Beckhoff, Rockwell, Mitsubishi, OPC DA, OPC AE, OPC HDA |

#### IBatchAsset

```csharp
Task<IReadOnlyList<AssetTagResult>> ReadManyAsync(IReadOnlyList<AssetTag> tags, CancellationToken cancellationToken = default);
Task<IReadOnlyList<AssetTagResult>> WriteManyAsync(IReadOnlyList<AssetTag> tags, IReadOnlyList<object> values, CancellationToken cancellationToken = default);
```

Implement this when the protocol can read or write several items in one request, e.g. ADS sum commands, S7 multi-variable reads, CIP Multiple Service Packets, MC multiple-block commands or coalesced Modbus register ranges.

* The poll loop calls `ReadManyAsync` whenever more than one tag of the asset is due in the same cycle. A single due tag still goes through `ReadAsync`.
* The OPC UA Write service calls `WriteManyAsync` when one Write request contains more than one value for the asset. A single write still goes through `WriteAsync`.
* Return exactly one `AssetTagResult` per tag, in the order of `tags`. Use `AssetTagResult.Success(value)` (`Success()` for writes) or `AssetTagResult.Failure(exception)`. A failed tag only gets a bad status on its own variable.
* Throw only when the whole request failed, e.g. the connection dropped. The host then marks all tags of the batch bad and reconnects the asset, exactly as for a failing `ReadAsync`.
* The driver is responsible for splitting a batch into protocol-sized chunks (PDU size, item limits) and may fall back to single requests for items that do not fit.

#### IObservableAsset

```csharp
event EventHandler<AssetTagValueChangedEventArgs> TagValueChanged;
```

Implement this when the device pushes value changes, e.g. BACnet change-of-value (COV) notifications.

* Raise `TagValueChanged` with the same `AssetTag` instance the host passed to `ReadAsync`, and the value as `ReadAsync` would return it (an `AssetValue` carries a quality and source timestamp). Remember which tags read a subscribed item when `ReadAsync` is called for them.
* UA Edge Translator subscribes when the asset is created and applies a pushed value to the tag's variable at once. Values pushed for tags of other users of a [shared connection](#wot-connectivity-11-registry-preview) are ignored by assets they do not belong to. Polling continues at the tag's `pollingTime` as the fallback and refresh, so the event may be raised from any thread, but must not block.
* WoT Connectivity `observeproperty` subscriptions of the tag get a notification for each pushed value too.

#### IEventingAsset

```csharp
event EventHandler<AlarmEvent> AlarmReceived;
void StartEventSubscription();
void RefreshEventSubscription();
void StopEventSubscription();
```

Implement this when the device pushes alarms or events.

* When the asset is created, UA Edge Translator adds an `Alarms` object with the `EventNotifier` attribute under the asset, subscribes to `AlarmReceived` and calls `StartEventSubscription()`. It calls `StartEventSubscription()` again after a reconnect, and `StopEventSubscription()` when the asset is deleted.
* Each `AlarmEvent` is reported as an OPC UA event (or as an alarm condition, see `IConditionAsset`) with the `Alarms` object as its source. Events go through a bounded queue of 512 entries, so raising `AlarmReceived` never blocks the driver. When the queue is full, new events are dropped.
* `RefreshEventSubscription()` is for drivers that need to re-arm a device subscription. The host does not call it itself.

#### IConditionAsset

```csharp
Task<uint> AcknowledgeAsync(byte[] eventId, string comment, string acknowledgerId, CancellationToken cancellationToken = default);
Task<uint> SetConditionEnabledAsync(string source, string conditionName, bool enable, CancellationToken cancellationToken = default);
Task<IReadOnlyList<AlarmEvent>> RefreshConditionsAsync(CancellationToken cancellationToken = default);
```

`IConditionAsset` extends `IEventingAsset` for devices that keep a condition state.

* The OPC UA Acknowledge, Enable and Disable methods of a condition are forwarded to `AcknowledgeAsync` and `SetConditionEnabledAsync`. Return an OPC UA status code (`StatusCodes.Good` on success); it is passed back to the client.
* An OPC UA ConditionRefresh calls `RefreshConditionsAsync`. Return the current state of the device's conditions; the host reports them between the RefreshStart and RefreshEnd events.

#### IHistoricalAsset

```csharp
Task<AssetHistoryCapabilities> GetHistoryCapabilitiesAsync(AssetTag tag, CancellationToken cancellationToken = default);
Task<AssetHistoryReadResult<AssetValue>> ReadRawAsync(AssetTag tag, DateTime? startTime, DateTime? endTime, uint maxValues, bool returnBounds, CancellationToken cancellationToken = default);
Task<AssetHistoryReadResult<AssetModifiedValue>> ReadModifiedAsync(AssetTag tag, DateTime? startTime, DateTime? endTime, uint maxValues, CancellationToken cancellationToken = default);
Task<AssetHistoryReadResult<AssetValue>> ReadProcessedAsync(AssetTag tag, DateTime startTime, DateTime endTime, TimeSpan processingInterval, string aggregate, CancellationToken cancellationToken = default);
Task<AssetHistoryReadResult<AssetValue>> ReadAtTimeAsync(AssetTag tag, IReadOnlyList<DateTime> timestamps, CancellationToken cancellationToken = default);
Task<IReadOnlyList<uint>> UpdateAsync(AssetTag tag, AssetHistoryUpdateType updateType, IReadOnlyList<AssetValue> values, CancellationToken cancellationToken = default);
Task<uint> DeleteRawAsync(AssetTag tag, DateTime? startTime, DateTime? endTime, CancellationToken cancellationToken = default);
Task<IReadOnlyList<uint>> DeleteAtTimeAsync(AssetTag tag, IReadOnlyList<DateTime> timestamps, CancellationToken cancellationToken = default);
```

Implement this when the device or system stores history (a historian, an HDA server).

* `GetHistoryCapabilitiesAsync` is called once per variable. Return `null` if the tag has no history. Otherwise the variable gets the HistoryRead access level, HistoryWrite as well if `SupportsUpdates` is set, and `Historizing` is set.
* HistoryRead (raw, modified, processed and at-time) and HistoryUpdate (insert, replace, insert-replace and delete) are mapped onto the methods above. `aggregate` is the browse name of the OPC UA aggregate, e.g. `Average`.
* All times are UTC. A `null` start or end time is unspecified. A start time later than the end time means the values are returned in reverse order.
* `UpdateAsync` and `DeleteAtTimeAsync` return one OPC UA status code per value or timestamp.

#### Driver-level extensions

* `IProtocolDriverSchemeAliases.SchemeAliases` lists further URI schemes (e.g. older spellings) that the driver also accepts besides `IProtocolDriver.Scheme`.
* `IProtocolDriver.RegisterStructureTypes(ThingDescription td, UANodeManager nodeManager)` has an empty default implementation. Override it to register structured DataTypes (for example PLC structures or UDTs) with the node manager. It is called when the Thing Description is loaded, in the Thing Description's own namespace and before its variables are created, so the variables can use those DataTypes.
* `IProtocolDriver.GetAssetIdentityAsync(string assetEndpoint, CancellationToken)` returns the `AssetIdentity` (manufacturer, model and version) the asset reports about itself, or `null` when it reports nothing. The default implementation returns `null`. The **Generate Thing Description** dialog on the [Assets](#assets) page uses it to prefill the make and model; the host cancels the query after 10 seconds and treats a failure like `null`. The query opens its own short-lived connection, so it must not disturb an onboarded asset. These drivers implement it:

  | Driver | Source | Manufacturer | Model | Version |
  |---|---|---|---|---|
  | Modbus TCP, Modbus RTU | Read Device Identification (function code 43/14), regular category, else basic | VendorName | ModelName, else ProductName, else ProductCode | MajorMinorRevision |
  | Mitsubishi | MC protocol Read CPU model name (command 0x0101) | Mitsubishi Electric | CPU model name | – |
  | Siemens | SZL 0x0011 and 0x001C | Siemens | Module type name and order number | Firmware version (record 7 of SZL 0x0011) |
  | Rockwell | EtherNet/IP ListIdentity | Rockwell Automation (vendor ID 1) | Product name | Revision major.minor |
  | Beckhoff | ADS Read Device Info | Beckhoff Automation | Device name | TwinCAT version |
  | IEC 61850 | MMS Identify | Vendor name | Model name | Revision |
  | OPC UA | `Server_ServerStatus_BuildInfo` | ManufacturerName | ProductName | SoftwareVersion |
  | BACnet | Device object | vendor-name | model-name | firmware-revision, else application-software-version |
  | SNMP | ENTITY-MIB (first chassis, else first entity), else UPS-MIB | entPhysicalMfgName / upsIdentManufacturer | entPhysicalModelName / upsIdentModel | software, else firmware revision |
  | Redfish | First System and first Manager | Manufacturer | Model | Manager FirmwareVersion, else System BiosVersion |
  | Matter | Basic Information cluster of a commissioned node | VendorName | ProductName | SoftwareVersionString |
  | OCPP | Last BootNotification of the charge point since the translator started | Vendor name | Model | Firmware version |

  A MELSEC PLC may accept only one MC protocol connection per port, so the query fails while the PLC is onboarded on the same port. EtherNet/IP ListIdentity is answered by the module at the IP address, so behind a route path (e.g. a 1756-EN2T in a ControlLogix rack) the dialog shows the Ethernet module rather than the CPU. OPC DA, AE and HDA servers are not queried, because their ProgID already names the server and their vendor information is free text; PI, KNX, HTTP, LoRaWAN and the mock driver have no identity service.

#### Concurrency

The host can call an asset from the poll loop, the OPC UA Write and Call services and the reconnect logic at the same time, so every `IAsset` (and optional interface) implementation must be safe for concurrent use. `IsConnected` and `GetRemoteEndpoint()` must not perform I/O.

### Asynchronous driver interfaces (breaking change)

`IAsset` and `IProtocolDriver` are asynchronous. This removes the sync-over-async blocking
(`.GetAwaiter().GetResult()` / `.Result`) that drivers previously needed when their transport was
async, and deliberately mirrors `IWotAssetProvider` in the OPC Foundation's
[`Opc.Ua.WotCon.Server`](https://github.com/OPCFoundation/UA-.NETStandard/tree/master/src/Opc.Ua.WotCon.Server)
library so that a future migration to it is an adapter rather than a rewrite.

If you maintain an out-of-tree driver, update it as follows:

| Old (synchronous) | New (asynchronous) |
| --- | --- |
| `void Connect(string ipAddress, int port)` | `Task ConnectAsync(string ipAddress, int port, CancellationToken)` |
| `void Disconnect()` | `Task DisconnectAsync(CancellationToken)` |
| `object Read(AssetTag tag)` | `Task<object> ReadAsync(AssetTag tag, CancellationToken)` |
| `void Write(AssetTag tag, object value)` | `Task WriteAsync(AssetTag tag, object value, CancellationToken)` |
| `string ExecuteAction(MethodState, IList<object>, ref IList<object> outputArgs)` | `Task<AssetActionResult> ExecuteActionAsync(MethodState, IList<object>, CancellationToken)` |
| `IAsset CreateAndConnectAsset(ThingDescription td, out byte unitId)` | `Task<AssetConnection> CreateAndConnectAssetAsync(ThingDescription td, CancellationToken)` |
| `IEnumerable<string> Discover()` | `Task<IReadOnlyList<string>> DiscoverAsync(CancellationToken)` |
| `ThingDescription BrowseAndGenerateTD(string assetName, string assetEndpoint)` | `Task<ThingDescription> BrowseAndGenerateTDAsync(string assetName, string assetEndpoint, CancellationToken)` |

Notes:

* `IAsset` now also derives from `IAsyncDisposable`, so implement `DisposeAsync()` to release the
  southbound connection.
* `IsConnected` and `GetRemoteEndpoint()` stay synchronous: they are pure in-memory state
  accessors and must never perform I/O.
* `ref`/`out` parameters are not allowed on async methods. Action outputs are returned in
  `AssetActionResult.Outputs` and the protocol unit id in `AssetConnection.UnitId`.
* Drivers whose transport is genuinely synchronous can simply wrap their existing code, e.g.
  `return Task.FromResult(value);` / `return Task.CompletedTask;`.

### Publishing the protocol drivers locally

When running UA Edge Translator from Visual Studio (natively or via the Docker launch profile), the drivers are loaded from `UAServer\drivers\<name>`. The Docker launch profile mounts the `UAServer` folder as `/app`, so the same folder is used inside the container. Each driver project has a `Properties\PublishProfiles\FolderProfile.pubxml` that publishes into that folder.

To republish every driver in one go, run the script in the repo root from PowerShell:

```powershell
.\publish-drivers.ps1
```

If script execution is blocked by policy, use `powershell -ExecutionPolicy Bypass -File .\publish-drivers.ps1`.

The script:

* finds every driver with a `FolderProfile.pubxml` (the test-only Mock driver has none and is skipped);
* runs `dotnet publish <driver>.csproj -c Debug -p:PublishProfile=FolderProfile` for each one, adding `-f net11.0` for the multi-targeted Matter driver. Both are passed explicitly because `dotnet publish` does not honor `Configuration` and `TargetFramework` from the publish profile;
* verifies that the deployed driver DLL in `UAServer\drivers\<name>` is identical (SHA-256) to the `bin\Debug\<tfm>` build output;
* prints one `OK`/`FAIL` line per driver, writes the full build output to `publish-logs\<driver>.log`, and exits with code 1 if any driver failed.

Stop any running UA Edge Translator instance (including the Docker debug container, e.g. `wslc stop UAEdgeTranslator` or `docker stop UAEdgeTranslator`) first, so the driver DLLs are not locked.

Republish the drivers whenever the OPC UA SDK version in `Directory.Packages.props` changes. Drivers built against a different SDK version than the server fail to load with `Could not load file or assembly 'Opc.Ua.Types, Version=...'`, and assets for those protocols then report `No driver installed for base URI`.

## Protocol driver allow-list (trust manifest)

Protocol drivers are loaded as in-process .NET assemblies and therefore run with the same privileges as UA Edge Translator itself. To prevent an attacker (or a misconfigured deployment) from dropping an arbitrary DLL into `/app/drivers` and having it executed, the loader supports an **opt-in SHA-256 allow-list manifest** that is itself **signed with [Sigstore](https://www.sigstore.dev/) (cosign keyless)** and verified at startup against the GitHub Actions identity that produced the driver pack.

### Trust model

The driver-pack image ships two files next to the drivers:

| Path | Purpose |
|---|---|
| `/drivers/drivers.allowlist.json` | SHA-256 hashes of every `*.dll` we are willing to load. |
| `/drivers/drivers.allowlist.sigstore.json` | cosign keyless Sigstore bundle that signs the manifest above. |

On startup, `DriverLoadContext` first verifies the bundle, pins the signing identity to the GitHub Actions workflow that produced the driver pack, and only **then** uses the manifest to decide which DLLs to load. If the bundle is missing or fails verification the loader is **fail-closed** (no drivers are loaded) unless the operator explicitly opts in to a hash-only fallback for air-gapped deployments.

### Behavior

| Manifest | Bundle | Behavior |
|---|---|---|
| **Missing** | n/a | Loads every `*.dll` under `drivers/**` (legacy mode, backward compatible). A warning is written on every startup recommending that the manifest be added. |
| **Present**, signature **verified** against the pinned identity | present + valid | SHA-256 enforcement using the manifest. Refused DLLs are logged with their offending path and computed hash. |
| **Present**, **bundle missing** or **signature/identity mismatch** | — | Refuses to load **any** protocol driver. Set `DRIVER_ALLOWLIST_OFFLINE_MODE=allow-hash-only` to downgrade to hash-only enforcement (with a loud warning) for air-gapped sites. |
| **Present but empty / unparseable** | n/a | Refuses to load **any** protocol driver and logs an error. UA Edge Translator continues to start, but no southbound assets will work until the manifest is fixed. |

For production / enterprise deployments the signed manifest is mandatory — without it there is no trust boundary between the host and a third-party driver.

### Configuration

The signing identity defaults to the OPC Foundation driver-pack workflow. Override the defaults via environment variables when you publish your own driver pack from a fork:

| Env var | Default | Purpose |
|---|---|---|
| `DRIVER_ALLOWLIST_OIDC_ISSUER` | `https://token.actions.githubusercontent.com` | Fulcio OIDC issuer the signing certificate must come from. |
| `DRIVER_ALLOWLIST_OIDC_REPO` | `OPCFoundation/UA-EdgeTranslator` | GitHub `owner/repo` whose `.github/workflows/driver-pack.yml` is allowed to sign the manifest. The loader accepts both `refs/heads/main` and `refs/tags/v*` runs of that workflow file. |
| `DRIVER_ALLOWLIST_OFFLINE_MODE` | _unset_ (fail-closed) | Set to `allow-hash-only` to permit hash-only enforcement when the Sigstore bundle is missing or cannot be verified (air-gapped deployments). The loader logs a loud warning when this fallback is taken. |

### Manifest format

The file is a small JSON document at `drivers/drivers.allowlist.json` (UTF-8, no BOM):

```json
{
  "allowed": [
    { "name": "Modbus.dll",       "sha256": "9F86D081884C7D659A2FEAA0C55AD015A3BF4F1B2B0B822CD15D6C15B0F00A08" },
    { "name": "Siemens.dll",      "sha256": "2C26B46B68FFC68FF99B453C1D30413413422D706483BFA0F98A5E886266E7AE" },
    { "name": "RockwellEIP.dll",  "sha256": "FCDE2B2EDBA56BF408601FB721FE9B5C338D10EE429EA04FAE5511B68FBF8FB9" }
  ]
}
```

Notes:
* The `name` field is for human readability only — matching is done **by hash**, not by file name, so renaming a DLL does not bypass the check.
* Hashes are uppercase hexadecimal SHA-256 of the raw DLL bytes; case is ignored when matching.
* **Every** `*.dll` in a driver folder is hashed before the loader decides what to do with it, so transitive managed dependencies and native P/Invoke DLLs that ship alongside a driver must both be listed. Files that are not `*.dll` (`.so`, `.pdb`, config, etc.) are not enumerated and do not need an entry.
* Neither the manifest nor its `.sigstore.json` bundle needs to be listed.

### Generating the manifest

To compute the SHA-256 of a driver from PowerShell:

```powershell
Get-FileHash -Algorithm SHA256 .\drivers\Modbus\Modbus.dll | Select-Object Hash
```

Or from `bash` on Linux:

```bash
sha256sum drivers/Modbus/Modbus.dll
```

The published driver-pack image (`ghcr.io/opcfoundation/ua-edgetranslator-drivers:main`) **ships its own `/drivers/drivers.allowlist.json` and `/drivers/drivers.allowlist.sigstore.json`** that cover every DLL in every built-in driver folder. Both are produced by `.github/workflows/driver-pack.yml` from the exact bytes that get baked into the image; the bundle is created by `cosign sign-blob --bundle` using the workflow's GitHub Actions OIDC identity (no long-lived signing keys). If you only use the built-in drivers, you do not need to generate or sign anything yourself — just mount the driver-pack contents (manifest **and** bundle) into `/app/drivers`.

If you ship your own driver alongside the built-in ones, you must produce your own signed manifest covering both your DLLs and the built-in ones, and point `DRIVER_ALLOWLIST_OIDC_REPO` (and optionally `DRIVER_ALLOWLIST_OIDC_ISSUER`) at the workflow that signs it. Otherwise the loader will refuse to honor an unsigned manifest in fail-closed mode, or ignore your additional driver in `allow-hash-only` mode.

### Verifying enforcement

When the manifest is enforced you will see one of the following on startup:

```
Protocol driver allow-list /app/drivers/drivers.allowlist.json verified against Sigstore bundle /app/drivers/drivers.allowlist.sigstore.json (signer: issuer=..., san=...).
Protocol driver allow-list loaded from /app/drivers/drivers.allowlist.json with N entries; only matching SHA-256 hashes will be loaded.
```

and, for any DLL that does not match:

```
Refusing to load protocol driver assembly /app/drivers/Foo/Foo.dll: SHA-256 <hash> not in allow-list (/app/drivers/drivers.allowlist.json).
```

If the manifest is missing you will instead see:

```
Protocol driver allow-list /app/drivers/drivers.allowlist.json not found; loading every *.dll under /app/drivers. Production deployments should ship a signed allow-list manifest — see README.
```

## Software Bill of Materials (SBOM)

Every published artifact of UA Edge Translator comes with a [CycloneDX](https://cyclonedx.org/) SBOM listing the components it contains (NuGet packages with their versions, package URLs, hashes and licenses, and for container images also the OS packages of the base image). The SBOMs are generated by the GitHub Actions workflows, never edited by hand, and are signed with the workflow's GitHub Actions OIDC identity (Sigstore keyless, no long-lived signing keys):

| Artifact | SBOM | Where to get it |
|---|---|---|
| UA Edge Translator image `ghcr.io/opcfoundation/ua-edgetranslator` ([Docker](.github/workflows/docker-publish.yml)) | BuildKit SPDX SBOM and SLSA provenance in the image index, and a [syft](https://github.com/anchore/syft) CycloneDX SBOM attached as a cosign attestation; the image itself is cosign-signed | From the registry (see below), or the workflow artifact of the run |
| Driver pack image `ghcr.io/opcfoundation/ua-edgetranslator-drivers` ([Docker (Driver Pack)](.github/workflows/driver-pack.yml)) | Same as the UA Edge Translator image | From the registry (see below), or the workflow artifact `ua-edgetranslator-drivers.cdx.json` |
| UA WoT Mapper image `ghcr.io/opcfoundation/ua-edgetranslator/wot-mapper` ([Docker (WoT Mapper)](.github/workflows/docker-publish-wotmapper.yml)) | Same as the UA Edge Translator image | From the registry (see below), or the workflow artifact of the run |
| Windows MSIs ([Docker (Driver Pack)](.github/workflows/driver-pack.yml)) | syft CycloneDX SBOM of everything the MSI installs (the self-contained server, the .NET runtime and every driver), attested against the MSI with [`actions/attest`](https://github.com/actions/attest) | `UAEdgeTranslator-<version>-<platform>.cdx.json` next to the MSI on the [release](https://github.com/OPCFoundation/UA-EdgeTranslator/releases) and the [windows-installer-latest](https://github.com/OPCFoundation/UA-EdgeTranslator/releases/tag/windows-installer-latest) pre-release |
| Source (every [CI](.github/workflows/ci.yml) build, pull requests included) | CycloneDX SBOM of the NuGet dependency graph of every project of `UAEdgeTranslator.sln` except the tests, generated with the [CycloneDX .NET tool](https://github.com/CycloneDX/cyclonedx-dotnet) | Workflow artifact `sbom-dependencies` of the CI run |

The images are only signed and attested when they are published (pushes to `main` and release tags), not for pull requests.

### Verifying the SBOM of a container image

Verify the signature of the CycloneDX attestation and extract the SBOM with [cosign](https://docs.sigstore.dev/cosign/system_config/installation/):

```bash
cosign verify-attestation --type cyclonedx \
  --certificate-identity-regexp '^https://github.com/OPCFoundation/UA-EdgeTranslator/' \
  --certificate-oidc-issuer https://token.actions.githubusercontent.com \
  ghcr.io/opcfoundation/ua-edgetranslator:main \
  | jq -r '.payload' | base64 -d | jq '.predicate' > ua-edgetranslator.cdx.json
```

The same works for `ghcr.io/opcfoundation/ua-edgetranslator-drivers:main` and `ghcr.io/opcfoundation/ua-edgetranslator/wot-mapper:main`. The image signature is checked with `cosign verify` and the same `--certificate-identity-regexp` and `--certificate-oidc-issuer`. The BuildKit SBOM (SPDX, one per platform) can be read without cosign:

```bash
docker buildx imagetools inspect ghcr.io/opcfoundation/ua-edgetranslator:main --format '{{ json .SBOM }}'
```

### Verifying the SBOM of an MSI

Download the MSI and its `.cdx.json` from the release and check that the SBOM attestation was issued for this MSI by the workflow of this repository with the [GitHub CLI](https://cli.github.com/):

```bash
gh attestation verify UAEdgeTranslator-<version>-x64.msi \
  --repo OPCFoundation/UA-EdgeTranslator \
  --predicate-type https://cyclonedx.org/bom
```

Add `--format json` to print the attested SBOM, which is identical to the `.cdx.json` release asset.

### Generating a dependency SBOM locally

The CycloneDX .NET tool is pinned in the repository's tool manifest (`.config/dotnet-tools.json`). From the repository root:

```bash
dotnet tool restore
dotnet restore UAEdgeTranslator.sln
dotnet CycloneDX UAEdgeTranslator.sln --exclude-test-projects --disable-package-restore \
  --output sbom --filename ua-edgetranslator.cdx.json --output-format Json \
  --set-name "UA Edge Translator" --set-version 1.3.0
```

The tool reads the license and package metadata from nuget.org; where nuget.org is not reachable, pass your NuGet feed (mirror) with `--url <feed>/v3/index.json`. To list what a built image or folder contains instead (including the .NET runtime and OS packages), run [syft](https://github.com/anchore/syft), e.g. `syft dir:Installer/obj/stage/x64 -o cyclonedx-json` after building the MSI.

## Generating WoT Thing Descriptions from PLC Engineering Tools

The `UA-WoTGenerator` tool in this repository converts data exported from common PLC engineering tools into WoT Thing Model files (`*.tm.jsonld`) that UA Edge Translator can consume after the placeholders (e.g. `{{address}}`, `{{port}}`, `{{name}}`) have been filled in. The dashboard's [WoT Files](#wot-files) page does this for you: import the Thing Model there and enter the placeholder values in its **Create Thing Description** dialog.

It currently supports input from:

| Vendor / Source | Input file | Produced binding |
|---|---|---|
| Beckhoff TwinCAT | `*.tmc` (TwinCAT Module Class) | ADS / `AdsForm` |
| Rockwell Studio 5000 / RSLogix 5000 | `*.csv` (tag / UDT export) | EtherNet/IP (`EIPForm`) |
| Mitsubishi GX Works3 | `*.csv`, `*.txt` (global label export) | MC protocol (`McForm`) |
| Schneider Electric EcoStruxure Control Expert / Unity Pro | `*.xsy` (variables export), `*.xef`, `*.zef` (application exchange file) | Modbus TCP (`ModbusForm`) |
| Schneider Electric EcoStruxure Machine Expert | `*.xml` (PLCopen XML export) | Modbus TCP (`ModbusForm`) |
| Schneider Electric EcoStruxure Machine Expert - Basic / SoMachine Basic | `*.smbp` (project file) | Modbus TCP (`ModbusForm`) |
| Generic Modbus point list (Azure IoT format) | `*.csv` | Modbus TCP (`ModbusForm`) |
| Siemens TIA Portal V15.1..V21 | `*.ap15_1`, `*.ap16` .. `*.ap21` (project file) | S7Comm (`S7Form`) |
| OPC UA | `*.NodeSet2.xml` | OPC UA (`GenericForm`) |
| AutomationML | `*.aml` | `GenericForm` |
| Asset Administration Shell — Asset Interface Description | `*.aas.json` | Modbus or `GenericForm` |

The tool scans its **current working directory**, processes every recognized file it finds, and writes a `<inputName>.tm.jsonld` next to it (Siemens projects emit one file per PLC: `<projectName>_<plcName>.td.jsonld`).

### Building the UA-WoTGenerator Tool

`UA-WoTGenerator` multi-targets `net48` (.NET Framework 4.8) and `net11.0`, x64 only. The `net48` build is what loads the Siemens TIA Openness API (Openness is x64-only and ships as .NET Framework assemblies); the `net11.0` build is used by the other importers (AutomationML, Beckhoff TMC, Rockwell CSV, Mitsubishi GX Works3 labels, Schneider Electric exports, Modbus CSV, OPC UA NodeSet2, AAS).

```powershell
cd UA-EdgeTranslator
dotnet build UA-WoTGenerator\UA-WoTGenerator.csproj -c Release /p:Platform=x64
```

Run UA-WoTGenerator from any directory containing input files:

```powershell
cd <folder containing your engineering exports>
& "<repo>\UA-WoTGenerator\bin\x64\Release\net48\UA-WoTGenerator.exe"
```

> Use the `net48` output for Siemens TIA projects (Openness requires .NET Framework). Use `net11.0` for the other importers if you prefer a modern runtime.

Each generated `*.td.jsonld` can then be uploaded to UA Edge Translator via the OPC UA File API exposed under the asset node, or copied into `/app/settings` for it to be picked up at start‑up (after replacing the `{{...}}` placeholders with the real values for your asset).

### Beckhoff (TwinCAT) — exporting a `.tmc` file

1. Open the project in **TwinCAT XAE / Visual Studio**.
2. In the Solution Explorer, expand the PLC project node.
3. Right‑click the PLC project → **Properties** → **TMC File** (or **Build → TwinCAT Build → Build TMC File**) — the `*.tmc` is regenerated on every PLC build and lives next to the `*.tsproj` or under `<project>\_Boot\TwinCAT RT (x64)\Plc\`.
4. Copy that `*.tmc` next to `UA-WoTGenerator.exe` and run the tool.
5. The tool emits `<plcName>.tm.jsonld` with one Property per published symbol (those exposed in the ADS data area), following the W3C WoT ADS binding described in [Beckhoff ADS and Mitsubishi MC Protocol addressing](#protocol-driver-implementation-specifics), with the `base` placeholders `{{address}}` (the IPv4 address of the PLC), `{{amsNetId}}` and `{{amsPort}}`. Each elementary symbol gets a form with its `adsv:type` (for example `REAL` becomes `adsv:REAL` with a `number` property, `INT` becomes `adsv:INT` with an `integer` property and its range, `TIME` becomes `adsv:TIME` with a `string` property) and a `uav:mapToType` naming the OPC UA built-in DataType of its value (for example `nsu=http://opcfoundation.org/UA/;i=10`, `Float`, for `REAL`, and `String` for `TIME`), so its OPC UA variable gets that DataType instead of the [default for its `type`](#opc-ua-data-types-of-properties) (`Double` for `number`, `Int64` for `integer`); one-dimensional arrays of these types, except strings, become `array` properties with an `adsv:elementCount`. Structures and one-dimensional arrays of structures become `object` properties (or `array` properties of `object` items) with an `adsv:structureDefinition` built from the `<DataTypes>` of the `.tmc` file; members the binding cannot describe, such as pointers and bit members, are left out with a console message. Other arrays and other types are skipped with a console message. The Beckhoff driver applies the same mapping when it [browses a running PLC](#protocol-driver-implementation-specifics), which needs no `.tmc` file.

> Only symbols that appear in a TwinCAT data area (`<DataArea>`) are exported. Variables you want to read over ADS must therefore have the `{attribute 'TcLinkTo'}` / publish flag set in TwinCAT.

### Rockwell (Studio 5000 / RSLogix 5000) — exporting a tag CSV file

1. Open the controller project in **Studio 5000 Logix Designer** (or RSLogix 5000).
2. Open the **Tags** editor for the controller / program scope you want to expose.
3. Use **Tools → Export → Tags and Logic Comments…** and choose **CSV** as the output format. Make sure both **Tags** and **Comments** are included — the tool reads `COMMENT` rows to infer UDT field names.
4. Drop the resulting `*.csv` next to `UA-WoTGenerator.exe` and run it.
5. The tool emits `<csvName>.tm.jsonld` containing one Property per primitive tag and one structured Property per UDT‑typed tag (the field offsets inside the UDT are resolved at runtime by the Rockwell driver).

> The Rockwell driver also implements `BrowseAndGenerateTDAsync`, so you can alternatively let UA Edge Translator browse a connected controller live (no CSV needed) when the controller is reachable on the network.

### Mitsubishi (GX Works3) — exporting the global labels

1. Open the project in **GX Works3**.
2. In the **Navigation** window, right-click **Label** → **Global Label** (or a global label list under it) and choose **Export to File**. Either **Unicode text** (`*.txt`) or **CSV** (`*.csv`) works; GX Works3 writes both as tab-separated UTF-16 text.
3. Drop the exported file next to `UA-WoTGenerator.exe` and run it. A `*.csv` or `*.txt` whose header contains **Label Name**, **Data Type** and **Assign (Device/Label)** is read as a GX Works3 label export, and is not passed to the Rockwell or Modbus importers. The columns are found by their English header names, so their order does not matter.
4. The tool emits `<fileName>.tm.jsonld` following the [W3C WoT MC protocol binding](https://w3c.github.io/wot-binding-templates/bindings/protocols/mc/), with the `base` `mc://{{address}}:{{port}}/` and `mcv:series` `iQ-R`. Change `mcv:series` for another controller series (on iQ-F, for example, the device numbers of `X` and `Y` are octal). Each label assigned to a device becomes a property whose form addresses that device (`./D100:REAL`, `./X10:BOOL`). The GX Works3 types `Bit`, `Word [Signed]`, `Word [Unsigned]/Bit String [16-bit]`, `Double Word [Signed]`, `Double Word [Unsigned]/Bit String [32-bit]`, `FLOAT [Single Precision]`, `FLOAT [Double Precision]`, `Time`, `String(n)` and `String [Unicode](n)` map to `mcv:BOOL`, `INT`, `WORD`, `DINT`, `DWORD`, `REAL`, `LREAL`, `TIME`, `STRING` and `WSTRING`; the IEC names (`INT`, `ARRAY [0..9] OF REAL`, ...) are read too. Arrays such as `Word [Signed](0..9)` become `array` properties with an `mcv:elementCount`; multi-dimensional arrays are flattened. Labels on the input devices `X` and `DX` are read-only, and label comments become property descriptions.

> The MC protocol device commands address devices, not labels. Labels without a device assignment (in label memory) are skipped with a console message, as are constants, timers and counters, bits of word devices (`D100.3`), digit-specified devices (`K4M0`), and module access and link direct devices (`U3E0\G100`, `J1\W100`). Structured labels are skipped as well, because GX Works3 assigns a device to each member in the **Structure Device Setting**, which the label export does not contain. When the members of a structure occupy consecutive words of one device, describe it by hand with an `mcv:structureDefinition` (see the Mitsubishi driver note under [Protocol Driver Implementation Specifics](#protocol-driver-implementation-specifics)).

### Schneider Electric (EcoStruxure Control Expert / Machine Expert / Machine Expert - Basic) — exporting the variables

Modicon controllers serve their located memory through their Modbus TCP server, so the Schneider importer produces a Thing Model for the Modbus TCP driver. Its `base` is `modbus+tcp://{{address}}:{{port}}/1` for Control Expert and Machine Expert - Basic (Schneider recommends unit ID 1 to reach the application memory of the CPU) and `modbus+tcp://{{address}}:{{port}}/255` for Machine Expert, as the M241, M251 and M262 serve their `%MW` memory on unit ID 255 (their other unit IDs reach the exchange area of a **Modbus TCP Slave Device**). The default port is 502.

1. Export the variables:
   * **EcoStruxure Control Expert / Unity Pro** (M340, M580, Premium, Quantum): in the **Data Editor**, select the variables and use **File → Export** to write a variables file (`*.XSY`), or export the whole application with **File → Export Project** (`*.XEF`, or `*.ZEF` with the DTM configuration). The working project (`*.STU`) and archive (`*.STA`) are binary and cannot be read.
   * **EcoStruxure Machine Expert** (M241, M251, M262, LMC): right-click the application or the global variable lists in the **Devices** tree and use **Project → Export PLCopenXML…** (`*.xml`).
   * **EcoStruxure Machine Expert - Basic / SoMachine Basic** (M221): no export is needed; the project file (`*.smbp`) is XML and is read directly. Give the memory objects you want to reach a symbol in **Tools → Memory objects** (or the **Symbol list**) and save the project.
2. Drop the exported file next to `UA-WoTGenerator.exe` and run it. A `*.xsy`, `*.xef` or `*.zef` whose root element is `VariablesExchangeFile` or `FEFExchangeFile`, a `*.xml` in the PLCopen TC6 namespace (except `*.NodeSet2.xml`), and a `*.smbp` whose root element is `ProjectDescriptor`, is read as a Schneider export; other XML files are ignored.
3. The tool emits `<fileName>.tm.jsonld` following the [W3C WoT Modbus binding](https://w3c.github.io/wot-binding-templates/bindings/protocols/modbus/). Each located variable becomes a writable, observable property polled every second:
   * `%MWi` becomes the holding register `i`. Control Expert and Machine Expert - Basic overlap `%MDi` and `%MFi` with `%MWi` and `%MWi+1`, so they start at register `i`; Machine Expert (CODESYS) counts `%MDi` in double words and `%MLi` in long words, so they start at register `2i` and `4i`.
   * `%Mi` bits of Control Expert (`EBOOL`/`BOOL`) and Machine Expert - Basic become the coil `i`.
   * Machine Expert - Basic memory objects take their type from their area: `%M` is a `BOOL`, `%MW` an `INT`, `%MD` a `DINT` and `%MF` a `REAL`. Each symbolized `%M`, `%MW`, `%MD` and `%MF` object becomes a property named by its symbol, and the CPU reference (e.g. `TM221CE16R`) becomes the Thing Model description.
   * `INT`, `UINT`/`WORD`, `DINT`, `UDINT`/`DWORD`, `REAL`, `LINT`, `ULINT`/`LWORD` and `LREAL` map to `xsd:short`, `xsd:unsignedShort`, `xsd:integer`, `xsd:unsignedInt`, `xsd:float`, `xsd:long`, `xsd:unsignedLong` and `xsd:double`. `TIME` becomes an `xsd:unsignedInt` in milliseconds and `LTIME` an `xsd:unsignedLong` in nanoseconds. Machine Expert (CODESYS) stores `DATE` and `DT`/`DATE_AND_TIME` as seconds since 1970-01-01 and `TOD`/`TIME_OF_DAY` as milliseconds since midnight, so in a Machine Expert export they become an `xsd:unsignedInt` with that unit. Integer properties carry the range of their type, and variable comments become property descriptions.
   * Schneider controllers store the low word of a 32- or 64-bit value first, so those forms declare `modv:mostSignificantByte: true` and `modv:mostSignificantWord: false` (CDAB).
   * An array becomes one property of `type` `array` with `modv:elementCount`; a multi-dimensional array is flattened in the order the controller stores it (the last index fastest), up to 65536 elements. An array larger than one request (123 registers or 1968 coils) is expanded into one property per element, named `<name>_<index>` (`<name>_<row>_<column>` for two dimensions), when it has at most 256 elements, and skipped otherwise.
   * A structure (Machine Expert DUT, Control Expert DDT) whose declaration is in the export becomes a property of `type` `object` with a `modv:structureDefinition`, which UA Edge Translator turns into an OPC UA structure DataType `<TypeName>Type`. Members may be elementary types, strings, enumerations, aliases, arrays and nested structures, and an array of structures becomes one property as well. The importer lays the members out as the controller stores them: every member aligned to its size, up to 8 bytes for Machine Expert (CODESYS pack mode 8) and up to 4 bytes for Control Expert (M340/M580), and the structure padded to a multiple of its largest alignment; a Machine Expert `STRING(n)` takes n + 1 bytes (default 80 characters), a Control Expert `string[n]` n bytes (default 16). Enumerations are stored as their base type (`INT` by default). A structure larger than one request of 123 registers, one that contains itself, or one with an `EBOOL`, `WSTRING`, function block or other unsupported member is skipped with a console message.

> Only located variables are reachable over Modbus. Unlocated variables are counted in the console summary but not imported; locate the ones you need on `%MW` (or `%M`). Variables on I/O objects (`%I`, `%Q`, `%IW`, `%QW`, topological addresses), constants (`%KW`), system objects (`%S`, `%SW`), bits of words (`%MW10.3`) and byte-addressed memory (`%MX`, `%MB`) are skipped with a console message, as are function blocks, derived data types the export does not declare (export the DUTs or DDTs together with the variables), arrays of arrays, arrays too large to expand, 8-bit types, the BCD-coded `DATE`, `TOD` and `DT` of Control Expert, and strings outside structures (Schneider controllers store the first character in the low byte of a register, which the Modbus binding of a single value reads the other way round; inside a structure the layout states the byte order, so a string member reads as text). Machine Expert serves no coils, so its `BOOL` variables are skipped too. In a Machine Expert - Basic project, memory objects without a symbol are counted in the console summary but not imported, symbolized I/O objects are skipped with a console message, and system (`%S`, `%SW`), constant (`%KW`, `%KD`, `%KF`), timer, counter and other function block objects are not read. If the M221's **Modbus TCP Slave Device** (mapping table) is configured with unit ID 1, change the unit ID in the `base` to one that reaches the controller memory.

> [UA-WoTGenerator/SchneiderM251DriverTest](UA-WoTGenerator/SchneiderM251DriverTest/README.md) contains a Machine Expert test program for an M251 that animates a variable of every type the Modbus server can serve with sine, sawtooth, square and triangle waves, plus arrays, structures and an array of structures, together with its PLCopen XML export and step-by-step instructions for downloading it, exporting it and onboarding the generated Thing Model.

### Siemens (TIA Portal V15.1..V21) — using the project file directly

The Siemens importer drives the **TIA Portal Openness** API to walk the project's `PlcSoftware → BlockGroup → DataBlock` hierarchy and emit one Property per leaf interface member of every standard‑access (non‑optimized) data block, including byte and bit offsets.

#### Prerequisites (on the machine that runs the UA-WoTGenerator tool)

1. **TIA Portal V15.1, V16, V17, V18, V19, V20 or V21** installed locally. The project must be openable in that TIA version (older STEP 7 Classic projects must be migrated into TIA first).
2. For TIA Portal V15.1 / V16, install TIA Portal Openness (setup option in V15.1 / V16). V17+ ships Openness with the base install.
3. The current Windows user must be a member of the local **`Siemens TIA Openness`** group. Add the user (e.g. via `lusrmgr.msc`) and sign out / in.
4. Open your project.
5. For S7-1200 and 1500 PLCs, in TIA Portal, on every FB / DB you want to read:
   - Properties → **Attributes** → uncheck **"Optimized block access"** — without this there are no stable byte offsets and S7Comm classic cannot address individual variables. Optimized blocks are skipped by the importer with a warning.
6. For S7-1200 and 1500 PLCs, on the CPU itself:
   - Properties → **Protection & Security** → **Connection mechanisms** → enable **"Permit access with PUT/GET communication from remote partner"** (this is a runtime requirement for the S7 driver, not for the import).

> Siemens names the V15.1 install folder `Portal V15_1` (with an underscore) but the API sub-folder underneath is `PublicAPI\V15.1` (with a dot). The build script normalizes the underscore to a dot automatically; pass `/p:SiemensTIAPortalPath="C:\Program Files\Siemens\Automation\Portal V15_1"` if you need to target V15.1 explicitly.

#### Build configuration

By default the project file references TIA V21 at:

```
C:\Program Files\Siemens\Automation\Portal V21\PublicAPI\V21\net48\Siemens.Engineering.Base.dll
```

If you have a different version installed, e.g. V20, override the path on the command line:

```powershell
dotnet build UA-WoTGenerator\UA-WoTGenerator.csproj `
  -c Release /p:Platform=x64 `
  /p:SiemensTIAPortalPath="C:\Program Files\Siemens\Automation\Portal V20"
```

For V15.1 (note the underscore in the install-folder name), use:

```powershell
dotnet build UA-WoTGenerator\UA-WoTGenerator.csproj `
  -c Release /p:Platform=x64 `
  /p:SiemensTIAPortalPath="C:\Program Files\Siemens\Automation\Portal V15_1"
```

The Openness assemblies are referenced from the local TIA install with `<Private>false</Private>` and **never copied** into the output (Siemens forbids redistribution). At runtime the tool resolves them from the same install path; override with the `SIEMENS_TIA_PATH` environment variable if needed.

#### Password-protected projects (TIA Project User Management)

If the TIA project has **Project User Management** (UMAC) enabled, the importer needs valid credentials to open it — there is no way to remove the password once it has been set. Two paths are supported, and the importer picks one based on whether explicit credentials are supplied:

- If `SIEMENS_TIA_USERNAME` and `SIEMENS_TIA_PASSWORD` are both set, the importer goes straight to **Option 2** below and never attempts to attach to a running TIA Portal session. TIA Openness has no API to push UMAC credentials onto an already-attached interactive session (the UMAC callback fires only from the `Projects.Open(FileInfo, UmacDelegate)` overload), so attaching would silently inherit whatever authentication state the UI session happens to be in and the supplied credentials would be ignored.
- If the environment variables are unset (or empty), the importer first tries **Option 1** (attach), and falls back to **Option 2** without credentials if no running TIA process has the project open. For projects without User Management this is exactly the legacy behavior.

##### Option 1 (recommended when you don't want to script credentials): attach to a running TIA Portal session

The importer calls `TiaPortal.GetProcesses()` and looks for a TIA Portal instance that already has the target project file open. If one is found, it attaches to that session via `TiaPortalProcess.Attach()` (the version-portable entry point exposed by every supported Openness build from V15.1 onwards) and reuses the already-loaded `Project`. Because the user has already authenticated against UMAC interactively in the TIA UI, Openness **never invokes the credential callback**, so this path works even on Openness builds (e.g. TIA V15.1 / V16) that don't expose the UMAC-aware `Projects.Open(FileInfo, UmacDelegate)` overload required by Option 2 at all.

Workflow:

1. Launch TIA Portal interactively.
2. Open the protected project and log in at the UMAC prompt when TIA asks.
3. Leave TIA running and start the UA-WoTGenerator tool (with `SIEMENS_TIA_USERNAME` / `SIEMENS_TIA_PASSWORD` **unset**, otherwise the importer will skip attach and go to Option 2). Look for this line in the console output:

   ```
   Attaching to running TIA Portal process (PID …) that already has the project open.
   ```

4. The importer reuses your authenticated session and does **not** close the project or dispose the TIA instance when it finishes, so your editor session is left intact.

If you see the message

```
Attached to running TIA Portal session, but the project exposes no accessible PLC software.
```

then the interactive TIA user is not logged in to the UMAC-protected project (TIA hides protected nodes from Openness sessions that haven't authenticated). Log on via TIA (Project → 'Log on'), or close the project in TIA and re-run with `SIEMENS_TIA_USERNAME` / `SIEMENS_TIA_PASSWORD` set so the importer can open it headlessly with credentials.

The Windows user running UA-WoTGenerator must still be a member of the **Siemens TIA Openness** group; that requirement is enforced by Siemens at attach time.

##### Option 2: open headlessly with credentials from environment variables

When `SIEMENS_TIA_USERNAME` / `SIEMENS_TIA_PASSWORD` are set, the importer launches a headless `TiaPortalMode.WithoutUserInterface` instance and opens the file itself, passing the credentials through the UMAC callback:

```powershell
$env:SIEMENS_TIA_USERNAME = "<user defined in the TIA project>"
$env:SIEMENS_TIA_PASSWORD = "<password for that user>"
.\UA-WoTGenerator.exe
```

The importer invokes the Openness `UmacDelegate` overload of `Projects.Open` and populates the credentials object handed back to it. Because the credentials API changed between Openness versions (V17..V20 expose `UmacUserCredentials` with `Name` + `Conceal(SecureString)`; V21+ exposes `UmacCredentials` with `Name` + `Type` + `SetPassword(SecureString)` on a split-assembly layout), the importer discovers the overload and its members reflectively at runtime — a single build therefore works against every supported Openness version without per-version build flags. When either variable is empty or missing the importer takes Option 1 above and (if no running TIA has the project open) falls back to the unprotected `Projects.Open(FileInfo)`, so leaving these variables unset is the right choice for projects without User Management.

> **Note:** The UMAC-aware `Projects.Open(FileInfo, UmacDelegate)` overload was introduced in Openness V17 and is not present in V15.1 / V16. Because the importer discovers and invokes that overload reflectively, no per-version build flag is required — the same binary adapts at runtime to whichever Openness version is installed. When the resolved Openness build does not expose the overload (TIA V15.1 / V16) the headless code path prints a warning, ignores `SIEMENS_TIA_USERNAME` / `SIEMENS_TIA_PASSWORD`, and falls back to the unauthenticated `Projects.Open(FileInfo)`. On TIA V15.1 / V16, Option 1 above is therefore the only working route for UMAC-protected projects — leave the environment variables unset, open the project in TIA first, log in, and let the importer attach to that session.

#### Running the UA-WoTGenerator tool

1. Copy the **entire contents** of the TIA project folder (the files and folders, including e.g. the `*.ap21` file) into the folder `<repo root>\UA-WoTGenerator\bin\x64\Release\net48\`, so the path to the project file is `<repo root>\UA-WoTGenerator\bin\x64\Release\net48\<projectName>.ap21`, for example.
2. Run the tool:

   ```powershell
   cd UA-WoTGenerator\bin\x64\Release\net48
   .\UA-WoTGenerator.exe
   ```

3. For every PLC in the project, the tool emits `<projectName>_<plcName>.td.jsonld` containing one Property per leaf data block member, addressed by `s7:dbnumber`, `s7:start`, `s7:pos`, `s7:size` and `s7:maxlen` on the per-property `S7Form`. The PLC's IPv4 address (read from the PROFINET interface) and the CPU's rack are baked into the `base` field as `s7://<ip>:<rack>` (typically `s7://<ip>:0` for S7-1200 / S7-1500, since the runtime `SiemensProtocolDriver` interprets the URL's port component as the rack and assumes slot 0 for those CPUs).

> Files with extensions `.ap15_1`, `.ap16`, `.ap17`, `.ap18`, `.ap19`, `.ap20` and `.ap21` are all recognized; pick the one that matches your installed TIA version.

## Generating a Thing Description for a Fixed-Function Asset

Many industrial assets — power meters, drives, gateways, sensors, scanners, RFID readers, soft starters, IO‑Link masters, weighing terminals, etc. — are *fixed‑function*: their data model is hard‑wired by the vendor and shipped as a Modbus / EtherNet/IP / S7 / HTTP register or object map in the user manual. There is no engineering project to export, so the two practical paths to a Thing Description are:

### Option A (preferred): get the Thing Description directly from the vendor

Always check whether the vendor already publishes a machine‑readable description before generating one yourself. In order of preference:

1. A WoT Thing Description (`*.td.jsonld` / `*.tm.jsonld`) on the product page or GitHub.
2. An **Asset Administration Shell** (AAS) submodel **Asset Interface Description (AID)** package (`*.aas.json`, `*.aasx`). UA Edge Translator's `UA-WoTGenerator` can convert AID JSON files directly to WoT Thing Models — see the table above.
3. An **OPC UA companion specification NodeSet2** for the device class (`*.NodeSet2.xml`), e.g. from the [UA Cloud Library](https://uacloudlibrary.opcfoundation.org/). Also supported by `UA-WoTGenerator`.
4. A vendor‑provided **register / point list** (CSV, TMC (XML) for TwinCAT). For a generic Modbus point list in the Azure IoT format, the tool already imports it directly. For other CSV layouts, a small adapter in `UA-WoTGenerator` is usually a few minutes' work.

A vendor‑provided file is authoritative, has correct register addresses and scaling factors, and removes the risk of hallucinated fields. It also tends to be re‑usable across every customer of that device.

### Option B: generate the Thing Description from the user manual using an LLM

When no machine‑readable description is available, the asset's **user / reference manual PDF** almost always contains the full register or object map — Modbus tables, EtherNet/IP assembly definitions, OPC UA NodeIds, HTTP endpoints — together with data types, units and scaling factors. A modern multimodal LLM (ChatGPT, Microsoft Copilot, Claude, Gemini, etc.) can read the PDF and emit a WoT Thing Model in one step.

> **Tip**: for assets of the drivers that cannot browse (Modbus TCP and RTU, HTTP, Matter, LoRaWAN, KNX and Mitsubishi MC protocol), the dashboard does this for you: press **Add** on the [Assets](#assets) page, enter the endpoint, and enter the make and model when asked. A GitHub Copilot agent then generates the Thing Description with an adapted version of the prompt below and the binding's example, checks it with the protocol driver and shows it for review. It works from the model's knowledge of the asset rather than an uploaded manual, so use the manual workflow below for rare assets or when you have the manual at hand.

Recommended workflow:

1. Download the official **user manual / reference manual PDF** for your specific firmware revision from the vendor's website. Manuals labeled "Modbus reference", "Communication manual", "EDS file documentation" or similar are best — they contain the register tables you need.
2. Open a chat session with an LLM that supports file upload (e.g. ChatGPT, Microsoft 365 Copilot, Claude). Upload the PDF as an attachment.
3. Send the prompt below, replacing the angle‑bracketed values. Treat the prompt as a starting point — for unusual devices you may need to clarify which register table the LLM should focus on (some manuals contain several).

   > You are an industrial connectivity engineer. From the attached user manual for **\<vendor> \<product> \<firmware/rev>** generate a single WoT 1.1 Thing Model JSON document for use with the OPC Foundation UA Edge Translator.
   >
   > Use the `<protocol>` binding (one of: `modbus+tcp`, `modbus`, `eip`, `s7`, `http`, `opc.tcp`).
   >
   > Requirements:
   > - Output **only** the JSON, no prose.
   > - `@context` must be `["https://www.w3.org/2022/wot/td/v1.1"]`.
   > - `@type` must be `["tm:ThingModel"]`.
   > - `securityDefinitions` must be `{ "nosec_sc": { "scheme": "nosec" } }` and `security` must be `["nosec_sc"]`.
   > - `name` = `"{{name}}"`, `base` = `"<protocol>://{{address}}:{{port}}"`, `title` = product name.
   > - For each variable in the manual's register / object table, emit one entry under `properties` with: `type` (`number`/`integer`/`boolean`/`string`), `readOnly`, `observable: true`, and one form whose binding fields match the protocol.
   > - For Modbus use `ModbusForm` fields: `href` (e.g. `"40001?quantity=2"`), `op: ["readproperty","observeproperty"]`, `modv:type` (`xsd:float`/`xsd:integer`/`xsd:unsignedInt`/`xsd:short`/`xsd:unsignedShort`/`xsd:boolean`/`xsd:string`, with a `quantity` that matches the type: 1 register for 16-bit, 2 for 32-bit and 4 for 64-bit types), `modv:entity` (`HoldingRegister`/`InputRegister`), `modv:pollingTime` (ms), `modv:mostSignificantByte`, `modv:mostSignificantWord`, and `modv:multiplier` if the manual specifies a scaling factor. Big-endian values (ABCD) need both `modv:mostSignificantByte` and `modv:mostSignificantWord` `true`; word-swapped values (CDAB) need `modv:mostSignificantWord: false`.
   > - For EtherNet/IP use `EIPForm` fields: `href` (tag name), `op`, `type` (`xsd:REAL`, `xsd:DINT`, …), `pollingTime`.
   > - For Siemens S7 use `S7Form` fields: `href`, `op`, `s7:target` (`DB`/`MB`/`EB`/`AB`), `s7:dbnumber`, `s7:start`, `s7:pos`, `s7:size`, `s7:maxlen` (for STRING), `type`, `pollingTime`.
   > - Do **not** invent registers that are not in the manual. If a value in the manual is unclear, omit it rather than guessing.
   > - Use the original variable / register names from the manual as property keys, replacing spaces with underscores.

4. Save the LLM's response as `<assetName>.tm.jsonld` and **review it manually** against the manual:
   - Spot‑check a handful of register addresses, data types, byte/word order and scaling factors.
   - Confirm that read‑only registers are flagged `readOnly: true`.
   - Trim out anything you don't actually need to expose.
5. Replace the `{{name}}`, `{{address}}` and `{{port}}` placeholders with the real values for your asset (Eclipse's Edi{td}or WoT-file editor does this automatically for you).
6. Upload the file to UA Edge Translator using the OPC UA File API exposed under the asset node (or drop it into `/app/settings`) and let the matching protocol driver onboard the asset.

   Alternatively, skip step 5 and import the Thing Model directly with **Import WoT File** on the dashboard's [WoT Files](#wot-files) page. It asks for the placeholder values and the asset name, creates the Thing Description and onboards it.

> **Important**: an LLM can misread tables, especially in scanned PDFs, multi‑column layouts or manuals with several variants of the same register map. Always validate the produced Thing Description against the manual and against a live test read from the asset before deploying it to production.

## UA WoT Mapper

### Mapping WoT Properties to OPC UA Information Model Types

`UA-WoTGenerator` (above) produces WoT Thing Models whose properties are addressed by their native protocol binding (Modbus register, S7 offset, EtherNet/IP tag, etc.). To also surface that data in a specific OPC UA information model type, the `UA-WoTMapper` tool in this repository is a browser-based application that makes this mapping a drag-and-drop exercise.

> The same mapping is available inside UA Edge Translator itself, on the dashboard's [OPC UA Mappings](#opc-ua-mappings) page, which maps onto the running server's types and saves and onboards the result in one step.

![UA WoT Mapper](docs/screenshots/wotmapper.png)

### How to use the UA WoT Mapper

* **Left pane — WoT Thing Model/Description.** Open a Thing Model or Thing Description to list all of its properties; the loaded file name is shown at the top of the pane. Each property has a target OPC UA `NodeId` that defaults to `s=<property name>` and can be edited inline by clicking it. Mapped properties additionally show the OPC UA type and (for complex types) the field path they were mapped to.
* **Right pane — OPC UA nodeset browser.** Load an OPC UA `NodeSet2` information model either from a local `*.xml` file or directly from the [UA Cloud Library](https://uacloudlibrary.opcfoundation.org/); the loaded nodeset name is shown at the top of the pane. The tool resolves and downloads any referenced (dependency) nodesets automatically and shows which namespaces were loaded and which are still missing. The address space is presented as an expandable tree (scoped to the type hierarchy) in which the types belonging to the loaded nodeset are highlighted. Loaded files are retained when you switch to the Settings page and back.
* **Drag & drop mapping.** Drag any OPC UA type from the nodeset tree onto a WoT property to map them. If the target OPC UA type is a *complex* (structured) type, a dialog lets you pick which field of the structure the property maps to.
* **Suggest mapping.** Proposes mappings for every unmapped property with the same engine as the dashboard's [OPC UA Mappings](#opc-ua-mappings) page (see [How Suggest mapping works](#how-suggest-mapping-works)). It matches the properties against the types of the loaded nodesets and, when too few fit, ranks the companion models among the picked `NodeSet2` files and in the UA Cloud Library (searched by keyword and downloaded automatically, so a Cloud Library account must be configured: see [Configuring the UA Cloud Library connection](#configuring-the-ua-cloud-library-connection)), loads the best one (up to two) with its dependencies next to the loaded nodesets, and maps again. The nodeset tree then shows the added models, with the first one highlighted. Suggested properties show a **Suggested NN%** badge whose tooltip gives the reason. Review them, change or remove any, then save the mapped model. Running **Suggest mapping** without a loaded nodeset is fine: it loads what it needs.
* **GitHub Copilot agent (optional).** As in UA Edge Translator, a GitHub Copilot agent does the suggesting when `COPILOT_GITHUB_TOKEN` is set in the mapper's environment and the GitHub Copilot CLI is found, and the built-in heuristic is used otherwise; the result summary says which one ran. Get a token and install the CLI as described in [Configuring GitHub Copilot for Suggest mapping](#configuring-github-copilot-for-suggest-mapping); `COPILOT_CLI_PATH` and `COPILOT_MODEL` work the same way. The mapper has no settings page for them: set them in the `environmentVariables` of the launch profile in `UA-WoTMapper/Properties/launchSettings.json` (keep the token out of Git), or with `-e COPILOT_GITHUB_TOKEN=...` on `docker run`. The container image ships the CLI as `/usr/local/bin/copilot`; to build it behind a firewall, pass `--build-arg NPM_REGISTRY=<mirror URL>` (for Visual Studio, in `DockerfileBuildArguments` in the git-ignored `UA-WoTMapper/UA-WoTMapper.csproj.user`).
* **Save the mapped model.** Once the properties are mapped, save the updated Thing Model back out (`Save mapped model`). The tool declares each companion namespace a mapping uses in the JSON-LD `@context` (the first under the `uav` prefix, further ones as `ns1`, `ns2`, ...), the same way the OPC UA Mappings page does, and adds the per-property mapping metadata (`NodeId`, type node id and optional field path) so UA Edge Translator can expose the translated data via the referenced OPC UA Information Model.
* **Create a Thing Description.** For a loaded Thing Model, `Create Thing Description…` opens a dialog pre-populated with every `{{placeholder}}` found in the model. Fill in the values and save; the tool substitutes them, drops the `tm:ThingModel` marker, writes the resulting Thing Description to the server-side WoT directory (see `WOT_DIRECTORY` below) and immediately loads it in place of the Thing Model.

### Configuring the UA Cloud Library connection

The **Settings** page lets you configure the UA Cloud Library endpoint and credentials used to list and download nodesets:

* **Cloud Library URL** — defaults to `https://uacloudlibrary.opcfoundation.org`.
* **User name** / **Password** — your UA Cloud Library account credentials (a free account can be created at the URL above). These are blank by default.

The tool is **multi-tenant**: settings are held **per user** in the browser's protected session storage, so they survive a page refresh (F5) but stay private to that user and their session. Each user configures their own Cloud Library endpoint and credentials without seeing or affecting other users, and nothing is written to shared server-side storage. Loaded WoT files and OPC UA nodesets are likewise isolated per session. Changes on the Settings page are saved automatically.

Alternatively, the operator can configure a **server-wide account** with these environment variables, so that the nodeset list, dependency resolution and **Suggest mapping** download from the Cloud Library without anyone entering credentials:

* `CLOUDLIB_URL` - Cloud Library URL. Defaults to `https://uacloudlibrary.opcfoundation.org`.
* `CLOUDLIB_USERNAME` / `CLOUDLIB_PASSWORD` - the Cloud Library account. UA Edge Translator's `UACLURL`, `UACLUsername` and `UACLPassword` are accepted too.

The account is used by every user who has not entered credentials of their own on the Settings page, which shows that one is configured. Its password stays on the server and is never sent to the browser. For the Visual Studio **Docker** launch profile, add the variables to its `environmentVariables` in `UA-WoTMapper/Properties/launchSettings.json` (keep them out of Git); for `docker run`, pass them with `-e`.

#### Persisting generated Thing Descriptions

Generated Thing Descriptions are written to a server-side WoT directory, with each user session using its own isolated sub-directory. The base directory defaults to `App_Data/wot` under the content root and can be overridden with the `WOT_DIRECTORY` environment variable (map a volume there to persist the generated files).

Inside the container the application stores this writable state under `/app/App_Data`. Map `/app/App_Data` to a folder on the Docker host so the generated Thing Descriptions survive container restarts and re-creation, and are accessible from the host:

```powershell
docker run -d --name ua-wotmapper -p 8080:8080 `
  -v C:/uawotmapper/App_Data:/app/App_Data `
  ghcr.io/opcfoundation/ua-edgetranslator/wot-mapper:main
```

(On Linux/macOS use a host path such as `-v /opt/uawotmapper/App_Data:/app/App_Data`.)

### Building and running UA-WoTMapper

`UA-WoTMapper` targets `net11.0` and runs as a standard ASP.NET Core / Blazor Server web app.

Run it locally from the repository:

```powershell
cd UA-EdgeTranslator
dotnet run --project UA-WoTMapper\UA-WoTMapper.csproj
```

Then open the printed URL (e.g. `http://localhost:5124`) in a browser.

Alternatively, run the pre-built container image published to GitHub Container Registry (the container listens on port 8080; map `/app/App_Data` to persist settings and generated Thing Descriptions — see above):

```powershell
docker run -d --name ua-wotmapper -p 8080:8080 `
  -v C:/uawotmapper/App_Data:/app/App_Data `
  ghcr.io/opcfoundation/ua-edgetranslator/wot-mapper:main
```

To have it download nodesets and companion models from the UA Cloud Library without each user entering credentials, add `-e CLOUDLIB_USERNAME="REPLACE_ME" -e CLOUDLIB_PASSWORD="REPLACE_ME"` (see [Configuring the UA Cloud Library connection](#configuring-the-ua-cloud-library-connection)), and `-e COPILOT_GITHUB_TOKEN="REPLACE_ME"` for the GitHub Copilot agent.

Then open `http://localhost:8080` in a browser.

The `ghcr.io/opcfoundation/ua-edgetranslator/wot-mapper` image is built for `linux/amd64` and `linux/arm64` and published automatically by the [Docker (WoT Mapper)](.github/workflows/docker-publish-wotmapper.yml) GitHub Actions workflow on every push to `main` (tagged `main`) and for released version tags (e.g. `v1.2.3`). When debugging the project in Visual Studio with the **Docker** launch profile, `App_Data` is mounted automatically (via `containerRunArguments` in `launchSettings.json`).

Or build and run it as a Docker container yourself, from the repository root (the build needs the shared `ProjectionSuggestions` library and the root MSBuild files):

```powershell
cd UA-EdgeTranslator
docker build -f UA-WoTMapper/Dockerfile -t ua-wotmapper .
docker run -d --name ua-wotmapper -p 8080:8080 ua-wotmapper
```

On Windows, `wslc` can be used instead of `docker` for these commands (see [Using WSL containers instead of Docker Desktop on Windows](#using-wsl-containers-instead-of-docker-desktop-on-windows)).

The resulting mapped WoT Thing Model can then be converted into a Thing Description by filling in any placeholders and subsequently uploaded to UA Edge Translator, for example by importing the Thing Model on the dashboard's [WoT Files](#wot-files) page, which asks for the placeholder values and creates the Thing Description for you.

## Threat Model and Security Considerations

UA Edge Translator uses a zero trust security model and implements the following security features:
* UA Edge Translator runs within a Docker container in a restricted network environment and with limited permissions to the host system.
* UA Edge Translator comes with extensive logging to the console and to disk, but does not log any sensitive information such as passwords or private keys.
* OPC UA SHA256 sign & encrypt server security policy and username/password user authentication for secure communication between clients and the UA Edge Translator OPC UA server as well as between the UA Edge Translator OPC UA client protocol driver and OPC UA assets.
* OPC UA GDS Server Push provisioning mechanism for secure provisioning of the UA Edge Translator with issuer certificates and client certificates.
* TLS, username/password and client certificate authentication for the connections to MQTT, Kafka and NATS brokers. Publishing and Control are off by default.
* Secure WebSockets using TLS for secure communication with LoRaWAN Network Server and OCPP Central System.
* Client certificate authentication of OCPP charge points and LoRaWAN gateways, with trust lists of their own and a check of the charge point ID or gateway EUI.
* Matter Fabric persistence of certificates and keys in the /app/pki folder for secure communication with Matter assets.
* Protocol drivers are loaded as DLLs at runtime and drivers considered insecure can be easily turned off by removing the respective DLL from the "drivers" folder.

> **Note**: If the /app/pki folder is mapped to a folder on the Docker host, make sure to protect this folder since it contains private keys and certificates. For example, you can use BitLocker to encrypt the folder on the Docker host.

### STRIDE Analysis of OPC UA server interface
* Spoofing: Mitigated by OPC UA username/password authentication and client certificate authentication.
* Tampering: Mitigated by OPC UA message signing and encryption. Asset-management methods that alter the address space require a `SignAndEncrypt` secure channel. Asset names (taken from the Thing Description `name`) are validated against the [asset name rules](#asset-name-rules) and rejected rather than rewritten, so a crafted name cannot write outside `settings/` or take over another asset's polling state. Deleting an asset keeps its Thing Description file by default (see `DELETE_WOT_FILE_ON_ASSET_DELETE`), so an asset deleted by mistake or by a compromised client is restored from `settings/` on restart.
* Repudiation: Mitigated by OPC UA message signing and encryption, as well as append-only logging.
* Information Disclosure: Mitigated by OPC UA message encryption.
* Denial of Service: Mitigated by OPC UA secure channels and session management with maximums set for sessions, subscriptions, monitored items and message size limits.
* Elevation of Privilege: Mitigated by OPC UA user authentication, role-based access to the asset-management methods (`WOTCON_MANAGEMENT_ROLE`, `ConfigureAdmin` by default), an optional separate account for pushing certificates and trust lists (`OPCUA_GDS_USERNAME`), as well as a provisioning mode preventing read/write access to variables before GDS Push is carried out.

### STRIDE Analysis of the Diagnostics Dashboard (Web UI)
* Spoofing: Mitigated by mandatory HTTP Basic authentication with the `OPCUA_USERNAME` / `OPCUA_PASSWORD` credentials.
* Tampering: Mitigated by running every management action (Discover, Create, Delete, Import WoT File, Onboard All, certificate trust) through the same validated code paths as the OPC UA control interface, including the [asset name rules](#asset-name-rules) and the endpoint policy. Thing Description files are only deleted from the WoT Files page, or with the asset when `DELETE_WOT_FILE_ON_ASSET_DELETE` is set.
* Repudiation: Mitigated by append-only logging of every management action.
* Information Disclosure: HTTP Basic credentials are only Base64-encoded; place port `8081` behind a TLS-terminating reverse proxy when remote access is required.
* Denial of Service: Mitigated by serving the dashboard on a separate port from the OPC UA endpoint, so it can be firewalled independently.
* Elevation of Privilege: The dashboard is a trusted, authenticated administrator interface; do not expose port `8081` to untrusted networks.

### STRIDE Analysis of LoRaWAN and OCPP Secure WebSocket server interfaces
* Spoofing: Mitigated by TLS with client certificates. The LoRaWAN Network Server on port 5001 and the OCPP Central System on port 19521 require a trusted client certificate whose name matches the gateway EUI or the charge point ID, see [Trusting LoRaWAN gateways](#trusting-lorawan-gateways) and [Trusting OCPP charge points](#trusting-ocpp-charge-points). Ports 5000 and 19520, which are only open when `DISABLE_TLS` is set, have no authentication, so restrict access to them to known gateways and charge points.
* Tampering: Mitigated by TLS encryption for the LoRaWAN Network and OCPP Central System.
* Repudiation: Mitigated by TLS encryption for the LoRaWAN Network and OCPP Central System, as well as append-only logging.
* Information Disclosure: Mitigated by TLS encryption for the LoRaWAN Network and OCPP Central System.
* Denial of Service: Mitigated by limiting the size of each message while it is received (`OCPP_MAX_MESSAGE_BYTES` and `LORAWAN_MAX_MESSAGE_BYTES`), by disconnecting a charge point or gateway that does not read its messages within 10 seconds, and by limiting the connectors, transactions and meter readings kept per charge point and the number of connections (`OCPP_MAX_CONNECTIONS` and `LORAWAN_MAX_CONNECTIONS`). Connections that are still being set up are counted separately, so they cannot displace connected devices. They can keep new devices from connecting, so restrict access to the ports to known gateways and charge points.
* Elevation of Privilege: Mitigated by secure WebSocket communication, and by never sending the root keys of LoRaWAN devices to a gateway, which only receives its router configuration. An OCPP charge point or LoRaWAN gateway can only act under the ID in its certificate. Its trust does not extend to OPC UA.

### STRIDE Analysis of the MQTT, Kafka and NATS broker interfaces
* Spoofing: Mitigated by validating the broker's TLS certificate and by authenticating with a username/password, SAS token or client certificate. The sender of a command is not authenticated by UA Edge Translator itself, so restrict who may send to the command topic at the broker.
* Tampering: Mitigated by TLS encryption between UA Edge Translator and the broker. Messages are not signed end to end, so the broker must be trusted.
* Repudiation: Mitigated by append-only logging of every executed command with its target and result.
* Information Disclosure: Mitigated by TLS encryption, which is on by default, and by the broker's access control on the data and response topics. Unsent messages in `settings/unsent-messages/` are not encrypted; protect the `settings` volume accordingly.
* Denial of Service: Mitigated by limits on the message queue, the stored messages, the waiting commands and the number of history values per command, and by discarding outdated commands.
* Elevation of Privilege: Commands cannot write read-only variables, reach anything but the assets, or change the configuration, and are rejected in provisioning mode. Everyone who may send commands can operate the assets.
