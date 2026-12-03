using Drive.Contracts;

var builder = DistributedApplication.CreateBuilder(args);

// Fixed host ports keep connection strings and the two device configs stable between runs and away
// from the defaults other local projects use.
const int SqlPort = 1543;
const int AzuriteBlobPort = 10100;
const int ApiPort = 5290;

// Local development values only; nothing here reaches a deployed environment.
const string DevAdminEmail = "admin@drive.local";
const string DevAdminPassword = "DevAdmin123!";

// Device state lives under the repo's git-ignored .dev folder, one subtree per device.
var srcRoot = Path.GetFullPath(Path.Combine(builder.AppHostDirectory, ".."));
var devRoot = Path.GetFullPath(Path.Combine(builder.AppHostDirectory, "..", "..", ".dev"));

var sqlPassword = builder.AddParameter("sql-password", secret: true, value: "DevPass123!");

// Signs access tokens. In Azure the same setting is a Key Vault reference; this value is for local runs only.
var jwtSigningKey = builder.AddParameter("jwt-signing-key", secret: true, value: "local-dev-signing-key-not-for-deployment-0123456789");

var database = builder.AddSqlServer("sql", sqlPassword, port: SqlPort)
    .WithDataVolume("drive-sql-data")
    .WithLifetime(ContainerLifetime.Persistent)
    .AddDatabase("drivedb");

var blobs = builder.AddAzureStorage("storage")
    .RunAsEmulator(azurite => azurite
        .WithDataVolume("drive-azurite-data")
        .WithLifetime(ContainerLifetime.Persistent)
        .WithBlobPort(AzuriteBlobPort))
    .AddBlobs("blobs");

var migrator = builder.AddDotnetProject("migrator", Path.Combine(srcRoot, "Drive.Api.Migrator", "Drive.Api.Migrator.csproj"))
    .WithReference(database)
    .WaitFor(database)
    .WithArgs("migrate", "--cutover")
    .WithEnvironment(DriveEnvironment.BootstrapAdminEmail, DevAdminEmail)
    .WithEnvironment(DriveEnvironment.BootstrapAdminPassword, DevAdminPassword);

var api = builder.AddDotnetProject("api", Path.Combine(srcRoot, "Drive.Api", "Drive.Api.csproj"))
    .WithReference(database)
    .WithReference(blobs)
    .WaitFor(database)
    .WaitFor(blobs)
    .WaitForCompletion(migrator)
    .WithEnvironment("Drive__Auth__SigningKey", jwtSigningKey)
    .WithHttpEndpoint(port: ApiPort, name: "api")
    .WithHttpHealthCheck("/health");

foreach (var device in new[] { "device-a", "device-b" })
{
    var deviceRoot = Path.Combine(devRoot, device);
    var stateDirectory = Path.Combine(deviceRoot, "state");
    var syncFolder = Path.Combine(deviceRoot, "sync");
    Directory.CreateDirectory(stateDirectory);
    Directory.CreateDirectory(syncFolder);

    builder.AddDotnetProject(device, Path.Combine(srcRoot, "Drive.Cli", "Drive.Cli.csproj"))
        .WithReference(api)
        .WaitFor(api)
        .WithArgs("service", "run")
        .WithEnvironment(DriveEnvironment.ApiUrl, api.GetEndpoint("api"))
        .WithEnvironment(DriveEnvironment.StateDirectory, stateDirectory)
        .WithEnvironment(DriveEnvironment.SyncFolder, syncFolder)
        .WithEnvironment(DriveEnvironment.DeviceName, device)
        .WithEnvironment(DriveEnvironment.DevUserEmail, DevAdminEmail)
        .WithEnvironment(DriveEnvironment.DevUserPassword, DevAdminPassword);
}

builder.Build().Run();
