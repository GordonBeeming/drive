# Build context is the repository root:
#   docker build -f src/Drive.Api.Migrator/Dockerfile .
# The image is run with a verb: `migrate` applies migrations and creates the first admin, `sweep` runs housekeeping, `grant` creates the database users.
FROM mcr.microsoft.com/dotnet/sdk:11.0 AS build
WORKDIR /src

COPY global.json Directory.Build.props Directory.Packages.props .editorconfig ./
COPY src/Drive.Contracts/Drive.Contracts.csproj src/Drive.Contracts/
COPY src/Drive.ServiceDefaults/Drive.ServiceDefaults.csproj src/Drive.ServiceDefaults/
COPY src/Drive.Api/Drive.Api.csproj src/Drive.Api/
COPY src/Drive.Api.Migrator/Drive.Api.Migrator.csproj src/Drive.Api.Migrator/
RUN dotnet restore src/Drive.Api.Migrator/Drive.Api.Migrator.csproj

COPY src/Drive.Contracts src/Drive.Contracts
COPY src/Drive.ServiceDefaults src/Drive.ServiceDefaults
COPY src/Drive.Api src/Drive.Api
COPY src/Drive.Api.Migrator src/Drive.Api.Migrator
RUN dotnet publish src/Drive.Api.Migrator/Drive.Api.Migrator.csproj -c Release --no-restore -o /app

# The migrator links the API's data model, which needs the ASP.NET Core runtime.
FROM mcr.microsoft.com/dotnet/aspnet:11.0 AS runtime
WORKDIR /app
COPY --from=build /app .

USER $APP_UID
ENTRYPOINT ["dotnet", "Drive.Api.Migrator.dll"]
