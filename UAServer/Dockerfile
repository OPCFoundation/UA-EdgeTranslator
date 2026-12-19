#See https://aka.ms/containerfastmode to understand how Visual Studio uses this Dockerfile to build your images for faster debugging.

# Default to Debug so Visual Studio's Container Tools (F5 / "Docker" launch
# profile) get a debuggable image without any extra configuration. CI overrides
# this to Release via --build-arg in .github/workflows/docker-publish.yml.
ARG BUILD_CONFIGURATION=Debug

# GitHub Copilot CLI for the optional agentic "Suggest mapping" on the dashboard's
# OPC UA Mappings page (enabled by setting COPILOT_GITHUB_TOKEN at runtime). The CLI is a
# single self-contained binary published to npm per platform; it is downloaded for the
# target architecture and verified against the pinned SHA-512 of that npm package
# (`npm view @github/copilot-linux-<x64|arm64>@<version> dist.integrity`, base64 -> hex).
# When bumping COPILOT_CLI_VERSION, update both checksums. NPM_REGISTRY can point at an
# npm mirror; the checksum check still applies.
FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:11.0 AS copilot-cli
ARG TARGETARCH
ARG COPILOT_CLI_VERSION=1.0.118-2
ARG COPILOT_CLI_SHA512_AMD64=6a89d4880b286334d479af539975395bea7bf20feba22889bc90035711dc38381ae800c53e214eff8e9604d26b8bbe1d628f65682be02b3550eb03f371629318
ARG COPILOT_CLI_SHA512_ARM64=ca6e1fc9099b5ebedecceca6b407792e6389b57983d6b1f56f5e82a75ed44bdc9d5c82e07a6b595253f1521df874c662913b5a7e2a5c76100e08fb92a79a1d87
ARG NPM_REGISTRY=https://registry.npmjs.org
RUN set -eu; \
    case "${TARGETARCH:-amd64}" in \
      amd64) arch=x64; sha="${COPILOT_CLI_SHA512_AMD64}" ;; \
      arm64) arch=arm64; sha="${COPILOT_CLI_SHA512_ARM64}" ;; \
      *) echo "Unsupported architecture for the GitHub Copilot CLI: ${TARGETARCH}" >&2; exit 1 ;; \
    esac; \
    curl -fsSL -o /tmp/copilot.tgz "${NPM_REGISTRY%/}/@github/copilot-linux-${arch}/-/copilot-linux-${arch}-${COPILOT_CLI_VERSION}.tgz"; \
    echo "${sha}  /tmp/copilot.tgz" | sha512sum -c -; \
    mkdir -p /copilot; \
    tar -xzf /tmp/copilot.tgz -C /copilot --strip-components=1; \
    chmod 0755 /copilot/copilot; \
    rm /tmp/copilot.tgz

FROM mcr.microsoft.com/dotnet/aspnet:11.0 AS base
WORKDIR /app

# The native libplctag core (2.7+, extracted at runtime by libplctag.NativeImport for the
# Rockwell driver) links against libatomic.so.1 on x64 and arm64, which the aspnet image
# does not ship; without it loading "plctag" fails with DllNotFoundException.
RUN apt-get update \
 && apt-get install -y --no-install-recommends libatomic1 \
 && rm -rf /var/lib/apt/lists/*

EXPOSE 4840
EXPOSE 5000
EXPOSE 5001
EXPOSE 19520
EXPOSE 19521

# Blazor diagnostics dashboard (HTTP), served on a fixed port.
EXPOSE 8081

# The base image already ships with a non-root `app` user at UID/GID 1654 ($APP_UID).
# Running the server as root would let a compromised protocol driver (loaded as a plain
# .NET assembly) trivially escalate inside the container, especially when
# operators add --privileged for serial / Matter use cases.
RUN mkdir -p /app/pki /app/logs /app/settings /app/nodesets /app/drivers \
 && chown -R app:app /app

# Found on the PATH by the projection agent; it stays inactive until COPILOT_GITHUB_TOKEN is set.
COPY --from=copilot-cli /copilot/copilot /usr/local/bin/copilot

# TCP probe against the OPC UA listener so Docker / Kubernetes can tell the
# difference between "process running" and "OPC UA endpoint accepting
# connections". Uses a tiny bash one-liner so we don't have to install curl
# or netcat in the runtime image.
HEALTHCHECK --interval=30s --timeout=5s --start-period=30s --retries=3 \
    CMD bash -c 'exec 3<>/dev/tcp/127.0.0.1/4840' || exit 1

FROM mcr.microsoft.com/dotnet/sdk:11.0 AS build
ARG BUILD_CONFIGURATION
ARG INFORMATIONAL_VERSION=local-dev
ARG BUILD_NUMBER=0
WORKDIR /src

# Copy the repo-root MSBuild infrastructure that NuGet restore needs under
# central package management: Directory.Packages.props pins every version,
# Directory.Build.props enforces shared policy (TreatWarningsAsErrors etc.),
# and global.json pins the .NET SDK channel. Without these the restore fails
# with NU1015 ("PackageReference items do not have a version specified").
COPY ["Directory.Packages.props", "Directory.Build.props", "global.json", "./"]
COPY ["UAServer/UAEdgeTranslator.csproj", "UAServer/"]
COPY ["ProjectionSuggestions/ProjectionSuggestions.csproj", "ProjectionSuggestions/"]
RUN dotnet restore "UAServer/UAEdgeTranslator.csproj" /p:PlatformTarget=AnyCPU
COPY . .
WORKDIR "/src/UAServer"
ARG TARGET_FRAMEWORK=net11.0
RUN dotnet build "UAEdgeTranslator.csproj" -c $BUILD_CONFIGURATION -o /app/build -f $TARGET_FRAMEWORK /p:PlatformTarget=AnyCPU /p:InformationalVersion=$INFORMATIONAL_VERSION /p:BuildNumber=$BUILD_NUMBER

FROM build AS publish
ARG BUILD_CONFIGURATION
ARG INFORMATIONAL_VERSION=local-dev
ARG BUILD_NUMBER=0
ARG TARGET_FRAMEWORK=net11.0
RUN dotnet publish "UAEdgeTranslator.csproj" --no-restore -c $BUILD_CONFIGURATION -o /app/publish -f $TARGET_FRAMEWORK /p:UseAppHost=false /p:PlatformTarget=AnyCPU /p:InformationalVersion=$INFORMATIONAL_VERSION /p:BuildNumber=$BUILD_NUMBER

FROM base AS final
WORKDIR /app
COPY --from=publish --chown=app:app /app/publish .
USER app
ENTRYPOINT ["dotnet", "UAEdgeTranslator.dll"]