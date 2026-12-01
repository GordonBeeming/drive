using System.Net;
using Drive.Contracts;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Drive.Api.Tests;

public sealed class HealthTests(WebApplicationFactory<Program> factory) : IClassFixture<WebApplicationFactory<Program>>
{
    [Fact]
    public async Task Health_endpoint_answers_ok_without_a_token()
    {
        using var client = factory.CreateClient();

        var response = await client.GetAsync(Routes.Health);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task Unmapped_v1_route_is_not_found()
    {
        using var client = factory.CreateClient();

        var response = await client.GetAsync(Routes.Prefix + "/nothing-here");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }
}
