# syntax=docker/dockerfile:1

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

# Restore first so package downloads are cached between source changes.
COPY PorygonBot.slnx ./
COPY src/PorygonBot.Domain/PorygonBot.Domain.csproj src/PorygonBot.Domain/
COPY src/PorygonBot.Application/PorygonBot.Application.csproj src/PorygonBot.Application/
COPY src/PorygonBot.Infrastructure/PorygonBot.Infrastructure.csproj src/PorygonBot.Infrastructure/
COPY src/PorygonBot.Bot/PorygonBot.Bot.csproj src/PorygonBot.Bot/
RUN dotnet restore src/PorygonBot.Bot/PorygonBot.Bot.csproj

COPY src/ src/
RUN dotnet publish src/PorygonBot.Bot/PorygonBot.Bot.csproj -c Release -o /app --no-restore

# Optional: docker build --target test .
FROM build AS test
COPY tests/ tests/
RUN dotnet test tests/PorygonBot.Tests/PorygonBot.Tests.csproj -c Release

FROM mcr.microsoft.com/dotnet/runtime:10.0 AS final
WORKDIR /app

# SQLite database lives on a mounted volume.
RUN mkdir -p /data && chown app:app /data
VOLUME /data

ENV DATABASE_PATH=/data/porygonbot.db \
    DOTNET_ENVIRONMENT=Production

COPY --from=build /app .
USER app

# Migrates the database, connects to Discord and starts the sync worker.
ENTRYPOINT ["dotnet", "PorygonBot.Bot.dll"]
