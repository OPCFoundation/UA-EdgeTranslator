# GitHub Copilot CLI for the optional agentic "Suggest projection" (enabled by setting
# COPILOT_GITHUB_TOKEN at runtime), pinned and verified exactly like in UAServer/Dockerfile:
# downloaded from npm for the target architecture and checked against the SHA-512 of that
# package. When bumping COPILOT_CLI_VERSION, update both checksums (in both Dockerfiles).
# NPM_REGISTRY can point at an npm mirror; the checksum check still applies.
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
EXPOSE 8080
EXPOSE 8081

# Found on the PATH by the projection agent; it stays inactive until COPILOT_GITHUB_TOKEN is set.
COPY --from=copilot-cli /copilot/copilot /usr/local/bin/copilot

FROM mcr.microsoft.com/dotnet/sdk:11.0 AS build
WORKDIR /src

# Copy the repo-root MSBuild infrastructure that NuGet restore needs under
# central package management: Directory.Packages.props pins every version,
# Directory.Build.props enforces shared policy (TreatWarningsAsErrors etc.),
# and global.json pins the .NET SDK channel.
COPY ["Directory.Packages.props", "Directory.Build.props", "global.json", "./"]
COPY ["UA-WoTMapper/UA-WoTMapper.csproj", "UA-WoTMapper/"]
COPY ["ProjectionSuggestions/ProjectionSuggestions.csproj", "ProjectionSuggestions/"]
RUN dotnet restore "UA-WoTMapper/UA-WoTMapper.csproj"
COPY . .
WORKDIR "/src/UA-WoTMapper"
RUN dotnet publish "UA-WoTMapper.csproj" --no-restore -c Release -o /app/publish /p:UseAppHost=false

FROM base AS final
WORKDIR /app
COPY --from=build /app/publish .
ENTRYPOINT ["dotnet", "WotOpcUaMapper.dll"]
