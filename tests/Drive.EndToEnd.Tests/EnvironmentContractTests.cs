using Drive.Contracts;

namespace Drive.EndToEnd.Tests;

/// <summary>
/// The end-to-end suite drives two daemons under the AppHost. Until that harness exists this checks the
/// names the AppHost and daemons agree on, which is the part that breaks silently when they drift.
/// </summary>
public sealed class EnvironmentContractTests
{
    [Fact]
    public void Device_configuration_names_are_defined()
    {
        Assert.Contains(DriveEnvironment.ApiUrl, DriveEnvironment.All);
        Assert.Contains(DriveEnvironment.StateDirectory, DriveEnvironment.All);
        Assert.Contains(DriveEnvironment.SyncFolder, DriveEnvironment.All);
    }
}
