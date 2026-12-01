# Build context is the repository root:
#   docker build -f src/Drive.Api/Dockerfile .
FROM mcr.microsoft.com/dotnet/sdk:11.0 AS build
WORKDIR /src

# Project files first, so a source-only change reuses the restored packages.
COPY global.json Directory.Build.props Directory.Packages.props .editorconfig ./
COPY src/Drive.Contracts/Drive.Contracts.csproj src/Drive.Contracts/
COPY src/Drive.ServiceDefaults/Drive.ServiceDefaults.csproj src/Drive.ServiceDefaults/
COPY src/Drive.Api/Drive.Api.csproj src/Drive.Api/
RUN dotnet restore src/Drive.Api/Drive.Api.csproj

COPY src/Drive.Contracts src/Drive.Contracts
COPY src/Drive.ServiceDefaults src/Drive.ServiceDefaults
COPY src/Drive.Api src/Drive.Api
RUN dotnet publish src/Drive.Api/Drive.Api.csproj -c Release --no-restore -o /app

FROM mcr.microsoft.com/dotnet/aspnet:11.0 AS runtime
WORKDIR /app
COPY --from=build /app .

ENV ASPNETCORE_HTTP_PORTS=8080
EXPOSE 8080

# The base image ships a non-root account; $APP_UID is its numeric id.
USER $APP_UID
ENTRYPOINT ["dotnet", "Drive.Api.dll"]
