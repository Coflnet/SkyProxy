FROM mcr.microsoft.com/dotnet/sdk:10.0-noble@sha256:1c547a334138af68cb39bc40ac7cb312d805818994691ac7bd4548340947a0fa AS build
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

FROM mcr.microsoft.com/dotnet/aspnet:10.0.16-noble@sha256:a84a78a01d38f9fe54058562a507c0fc24f9193625a4d3df124755a985d14d72
RUN apt-get update \
    && apt-get install -y --only-upgrade --no-install-recommends libc6 libc-bin \
    && rm -rf /var/lib/apt/lists/*
WORKDIR /app

COPY --from=build /app .

ENV ASPNETCORE_URLS=http://+:8000

USER app

ENTRYPOINT ["dotnet", "SkyProxy.dll", "--hostBuilder:reloadConfigOnChange=false"]
