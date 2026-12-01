using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace Drive.Api.Data;

/// <summary>
/// Lets <c>dotnet ef</c> build the model without starting the API, which needs a signing key and
/// storage to boot. The connection string is never used to connect; it only selects the SQL Server provider.
/// </summary>
internal sealed class DesignTimeFactory : IDesignTimeDbContextFactory<DriveDbContext>
{
    public DriveDbContext CreateDbContext(string[] args)
    {
        var options = new DbContextOptionsBuilder<DriveDbContext>()
            .UseSqlServer("Server=.;Database=drive-design;Trusted_Connection=True;TrustServerCertificate=True")
            .Options;
        return new DriveDbContext(options);
    }
}
