# Build stage
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY MysticMotors.Server.csproj .
RUN dotnet restore
COPY . .
RUN dotnet publish -c Release -o /app

# Runtime stage
FROM mcr.microsoft.com/dotnet/runtime:10.0
WORKDIR /app
COPY --from=build /app .

# Copy track data
COPY TrackData/ ./TrackData/

# Expose the game server port
EXPOSE 7777/udp

# Default environment variables
ENV MM_SERVER_PORT=7777
ENV MM_MAX_PLAYERS=8
ENV MM_TICK_RATE=30

ENTRYPOINT ["dotnet", "MysticMotors.Server.dll"]
