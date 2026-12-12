FROM mcr.microsoft.com/dotnet/sdk:10.0-noble@sha256:aff8e56307cc2389d1b07d60a2d9512402361d445be6e24630e1edf89ae50bcd AS build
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

FROM mcr.microsoft.com/dotnet/aspnet:10.0.16-noble@sha256:e4f02c02f087efd118ac2d279306df7ef2c686945dd9e42e53a5666564830cd7
RUN apt-get update \
    && apt-get install -y --only-upgrade --no-install-recommends libc6 libc-bin \
    && rm -rf /var/lib/apt/lists/*
WORKDIR /app

COPY --from=build /app .

ENV ASPNETCORE_URLS=http://+:8000

USER app

ENTRYPOINT ["dotnet", "SkyProxy.dll", "--hostBuilder:reloadConfigOnChange=false"]
