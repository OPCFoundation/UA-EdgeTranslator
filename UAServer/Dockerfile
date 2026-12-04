#See https://aka.ms/containerfastmode to understand how Visual Studio uses this Dockerfile to build your images for faster debugging.

# Default to Debug so Visual Studio's Container Tools (F5 / "Docker" launch
# profile) get a debuggable image without any extra configuration. CI overrides
# this to Release via --build-arg in .github/workflows/docker-publish.yml.
ARG BUILD_CONFIGURATION=Debug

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