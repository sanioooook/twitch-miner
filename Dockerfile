# Native AOT build: the final image is a small Linux binary without the .NET runtime.
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
RUN apt-get update && apt-get install -y --no-install-recommends clang zlib1g-dev && rm -rf /var/lib/apt/lists/*
WORKDIR /src
COPY global.json TwitchMiner.slnx ./
COPY src/TwitchMiner/TwitchMiner.csproj src/TwitchMiner/
RUN dotnet restore src/TwitchMiner/TwitchMiner.csproj -r linux-x64
COPY src/ src/
RUN dotnet publish src/TwitchMiner/TwitchMiner.csproj -c Release -r linux-x64 -o /out --no-restore

FROM mcr.microsoft.com/dotnet/runtime-deps:10.0
WORKDIR /app
COPY --from=build /out/TwitchMiner /app/TwitchMiner
COPY src/TwitchMiner/config.example.json /app/config.example.json
# Mount a folder with config.json here; the token goes to /config/data
VOLUME /config
ENV TWITCHMINER_CONFIG=/config/config.json
ENTRYPOINT ["/app/TwitchMiner"]
