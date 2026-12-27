FROM mcr.microsoft.com/dotnet/sdk:10.0-noble@sha256:20ea3ff66cb468380b277c332b64cf816a385e44179a11f43fbd9385de4b0f60 AS build
WORKDIR /build

# Increment to bust Docker cache when upstream repos change
ARG CACHE_BUST=20261208
RUN git clone --depth=1 https://github.com/Coflnet/HypixelSkyblock.git dev && \
    git clone --depth=1 https://github.com/Coflnet/SkyUpdater.git && \
    git clone --depth=1 https://github.com/Ekwav/Hypixel.NET.git && \
    : "cache bust: ${CACHE_BUST}"
WORKDIR /build/sky
COPY SkyProxy.csproj SkyProxy.csproj
RUN dotnet restore
COPY . .
RUN dotnet publish -c Release -o /app \
    -p:PublishTrimmed=true \
    -p:TrimMode=partial \
    -p:ReadyToRun=true

FROM mcr.microsoft.com/dotnet/aspnet:10.0-noble@sha256:482bca7e7729e4a3231f67968b91a9ae167943e8d9f1c9b3e8f4ec0216c3afeb
RUN apt-get update \
    && apt-get install -y --only-upgrade --no-install-recommends libc6 libc-bin \
    && rm -rf /var/lib/apt/lists/*
WORKDIR /app

COPY --from=build /app .

ENV ASPNETCORE_URLS=http://+:8000

USER app

ENTRYPOINT ["dotnet", "SkyProxy.dll", "--hostBuilder:reloadConfigOnChange=false"]
