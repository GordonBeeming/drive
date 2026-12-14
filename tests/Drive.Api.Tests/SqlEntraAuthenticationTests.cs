using Microsoft.Data.SqlClient;

namespace Drive.Api.Tests;

/// <summary>
/// Every deployed workload signs in to SQL with <c>Authentication=Active Directory Default</c>. SqlClient only
/// honours that keyword when its Entra provider package is referenced, and without it the failure appears at the
/// first login in Azure, never in a test that talks to a SQL Server container.
/// </summary>
public sealed class SqlEntraAuthenticationTests
{
    [Theory]
    [InlineData(SqlAuthenticationMethod.ActiveDirectoryDefault)]
    [InlineData(SqlAuthenticationMethod.ActiveDirectoryManagedIdentity)]
    public void The_entra_sign_in_methods_have_a_provider(SqlAuthenticationMethod method)
    {
        Assert.NotNull(SqlAuthenticationProvider.GetProvider(method));
    }
}
