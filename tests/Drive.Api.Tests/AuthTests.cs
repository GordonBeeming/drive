using System.Net;
using System.Security.Claims;
using Drive.Api.Tests.Infrastructure;
using Drive.Contracts;
using Drive.Contracts.Auth;
using Drive.Contracts.Errors;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using System.Text;

namespace Drive.Api.Tests;

public sealed class AuthTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    [Fact]
    public async Task Health_endpoints_answer_without_a_token_or_client_version()
    {
        using var http = factory.CreateClient();
        Assert.Equal(HttpStatusCode.OK, (await http.GetAsync(Routes.Health)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await http.GetAsync(Routes.Alive)).StatusCode);
    }

    [Fact]
    public async Task Unmapped_v1_route_is_not_found()
    {
        var client = new ApiClient(factory.CreateClient());
        using var response = await client.SendAsync(HttpMethod.Get, Routes.Prefix + "/nothing-here");
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Login_returns_a_short_lived_token_pair_and_whoami_reads_it()
    {
        var user = await TestUser.CreateAsync(factory);

        Assert.Equal(15 * 60, user.Tokens.ExpiresInSeconds);
        var who = await user.Client.GetAsync<WhoAmIResponse>(Routes.WhoAmI);
        Assert.Equal(user.Email, who.Email);
        Assert.Equal(user.DeviceId, who.DeviceId);
        Assert.False(who.IsAdmin);
    }

    [Fact]
    public async Task Bad_credentials_are_refused_the_same_way_for_unknown_and_known_emails()
    {
        var user = await TestUser.CreateAsync(factory);
        var client = new ApiClient(factory.CreateClient());

        var wrongPassword = await client.ExpectAsync(HttpMethod.Post, Routes.Login, 401, ErrorCodes.InvalidCredentials, new LoginRequest(user.Email, "Wrong-password-1"));
        var unknown = await client.ExpectAsync(HttpMethod.Post, Routes.Login, 401, ErrorCodes.InvalidCredentials, new LoginRequest("nobody@test.local", "Wrong-password-1"));
        Assert.Equal(wrongPassword.Detail, unknown.Detail);
    }

    [Fact]
    public async Task Repeated_failures_lock_the_account()
    {
        var user = await TestUser.CreateAsync(factory);
        var client = new ApiClient(factory.CreateClient());
        for (var i = 0; i < 8; i++)
        {
            await client.ExpectAsync(HttpMethod.Post, Routes.Login, 401, ErrorCodes.InvalidCredentials, new LoginRequest(user.Email, "Wrong-password-1"));
        }

        await client.ExpectAsync(HttpMethod.Post, Routes.Login, 401, ErrorCodes.InvalidCredentials, new LoginRequest(user.Email, TestUser.Password));
    }

    [Fact]
    public async Task Routes_need_a_token()
    {
        var client = new ApiClient(factory.CreateClient());
        await client.ExpectAsync(HttpMethod.Get, Routes.WhoAmI, 401, ErrorCodes.Unauthorized);
        await client.ExpectAsync(HttpMethod.Get, Routes.Mounts, 401, ErrorCodes.Unauthorized);

        client.AccessToken = "not-a-token";
        await client.ExpectAsync(HttpMethod.Get, Routes.Mounts, 401, ErrorCodes.Unauthorized);
    }

    [Fact]
    public async Task Sign_up_is_closed_and_only_an_admin_adds_users()
    {
        var user = await TestUser.CreateAsync(factory);
        var anonymous = new ApiClient(factory.CreateClient());

        using var signUp = await anonymous.SendAsync(HttpMethod.Post, Routes.Prefix + "/auth/register", new LoginRequest("x@test.local", "Whatever-1234"));
        Assert.Equal(HttpStatusCode.NotFound, signUp.StatusCode);

        await user.Client.ExpectAsync(HttpMethod.Post, Routes.AdminUsers, 403, ErrorCodes.Forbidden, new CreateUserRequest("y@test.local", TestUser.Password));
        await anonymous.ExpectAsync(HttpMethod.Post, Routes.AdminUsers, 401, ErrorCodes.Unauthorized, new CreateUserRequest("y@test.local", TestUser.Password));
    }

    [Fact]
    public async Task Admin_creates_users_with_validation_and_no_duplicates()
    {
        var admin = await TestUser.AdminAsync(factory);
        var email = $"new-{Guid.NewGuid():N}@test.local";

        var created = await admin.PostAsync<UserInfo>(Routes.AdminUsers, new CreateUserRequest(email, TestUser.Password, true), HttpStatusCode.Created);
        Assert.True(created.IsAdmin);

        await admin.ExpectAsync(HttpMethod.Post, Routes.AdminUsers, 409, ErrorCodes.AlreadyExists, new CreateUserRequest(email, TestUser.Password));
        await admin.ExpectAsync(HttpMethod.Post, Routes.AdminUsers, 400, ErrorCodes.InvalidRequest, new CreateUserRequest("not-an-email", TestUser.Password));
        await admin.ExpectAsync(HttpMethod.Post, Routes.AdminUsers, 400, ErrorCodes.InvalidRequest, new CreateUserRequest($"weak-{Guid.NewGuid():N}@test.local", "short"));
    }

    [Fact]
    public async Task A_user_token_without_a_device_cannot_use_device_routes_until_one_is_registered()
    {
        var admin = await TestUser.AdminAsync(factory);
        var email = $"dev-{Guid.NewGuid():N}@test.local";
        await admin.PostAsync<UserInfo>(Routes.AdminUsers, new CreateUserRequest(email, TestUser.Password), HttpStatusCode.Created);

        var client = new ApiClient(factory.CreateClient());
        var tokens = await client.PostAsync<TokenResponse>(Routes.Login, new LoginRequest(email, TestUser.Password));
        Assert.Null(tokens.DeviceId);
        client.AccessToken = tokens.AccessToken;

        await client.ExpectAsync(HttpMethod.Get, Routes.Mounts, 403, ErrorCodes.Forbidden);
        Assert.Empty((await client.GetAsync<DeviceList>(Routes.Devices)).Items);

        var deviceId = DeviceId.New();
        var request = new RegisterDeviceRequest(deviceId, "laptop", "macos");
        var registered = await client.PostAsync<RegisterDeviceResponse>(Routes.Devices, request, HttpStatusCode.Created);
        Assert.Equal(deviceId, registered.Tokens.DeviceId);

        // Registering again is the same device, not a second one.
        var again = await client.PostAsync<RegisterDeviceResponse>(Routes.Devices, request);
        Assert.Equal(deviceId, again.Device.Id);
        Assert.Single((await client.GetAsync<DeviceList>(Routes.Devices)).Items);

        client.AccessToken = registered.Tokens.AccessToken;
        _ = await client.GetAsync<Drive.Contracts.Mounts.MountList>(Routes.Mounts);
    }

    [Fact]
    public async Task A_device_belongs_to_one_user()
    {
        var a = await TestUser.CreateAsync(factory);
        var b = await TestUser.CreateAsync(factory);

        await b.Client.ExpectAsync(HttpMethod.Post, Routes.Devices, 409, ErrorCodes.AlreadyExists, new RegisterDeviceRequest(a.DeviceId, "stolen", "macos"));
        Assert.Single((await b.Client.GetAsync<DeviceList>(Routes.Devices)).Items);

        // Nor can B log in bound to A's device.
        var client = new ApiClient(factory.CreateClient());
        await client.ExpectAsync(HttpMethod.Post, Routes.Login, 401, ErrorCodes.InvalidCredentials, new LoginRequest(b.Email, TestUser.Password, a.DeviceId));
    }

    [Fact]
    public async Task Login_with_a_registered_device_binds_the_token_to_it()
    {
        var user = await TestUser.CreateAsync(factory);
        var client = new ApiClient(factory.CreateClient());
        var tokens = await client.PostAsync<TokenResponse>(Routes.Login, new LoginRequest(user.Email, TestUser.Password, user.DeviceId));
        Assert.Equal(user.DeviceId, tokens.DeviceId);
    }

    [Fact]
    public async Task Refresh_rotates_the_token_and_reuse_of_a_rotated_one_revokes_the_family()
    {
        var user = await TestUser.CreateAsync(factory);
        var client = new ApiClient(factory.CreateClient());
        var first = user.Tokens;

        var second = await client.PostAsync<TokenResponse>(Routes.Refresh, new RefreshRequest(first.RefreshToken));
        Assert.NotEqual(first.RefreshToken, second.RefreshToken);
        Assert.Equal(user.DeviceId, second.DeviceId);

        var third = await client.PostAsync<TokenResponse>(Routes.Refresh, new RefreshRequest(second.RefreshToken));

        // Presenting the already-rotated token again, once the short grace for a lost response is over, means it
        // leaked: everything descended from it dies.
        factory.Clock.Advance(TimeSpan.FromSeconds(61));
        await client.ExpectAsync(HttpMethod.Post, Routes.Refresh, 401, ErrorCodes.Unauthorized, new RefreshRequest(first.RefreshToken));
        await client.ExpectAsync(HttpMethod.Post, Routes.Refresh, 401, ErrorCodes.Unauthorized, new RefreshRequest(third.RefreshToken));
    }

    [Fact]
    public async Task Refresh_tokens_are_stored_hashed()
    {
        var user = await TestUser.CreateAsync(factory);
        var stored = factory.WithDb(db => db.RefreshTokens.Select(t => t.TokenHash).ToList());
        Assert.DoesNotContain(user.Tokens.RefreshToken, stored);
    }

    [Fact]
    public async Task Logout_revokes_the_refresh_token_and_can_be_repeated()
    {
        var user = await TestUser.CreateAsync(factory);
        var client = new ApiClient(factory.CreateClient());

        await client.NoContentAsync(HttpMethod.Post, Routes.Logout, new LogoutRequest(user.Tokens.RefreshToken));
        await client.NoContentAsync(HttpMethod.Post, Routes.Logout, new LogoutRequest(user.Tokens.RefreshToken));
        await client.NoContentAsync(HttpMethod.Post, Routes.Logout, new LogoutRequest("never-issued"));
        await client.ExpectAsync(HttpMethod.Post, Routes.Refresh, 401, ErrorCodes.Unauthorized, new RefreshRequest(user.Tokens.RefreshToken));
    }

    [Fact]
    public async Task An_expired_access_token_is_refused_and_a_refresh_token_outlives_it()
    {
        var user = await TestUser.CreateAsync(factory);
        var client = new ApiClient(factory.CreateClient()) { AccessToken = user.Tokens.AccessToken };
        _ = await client.GetAsync<WhoAmIResponse>(Routes.WhoAmI);

        factory.Clock.Advance(TimeSpan.FromMinutes(16));
        await client.ExpectAsync(HttpMethod.Get, Routes.WhoAmI, 401, ErrorCodes.Unauthorized);
        var renewed = await client.PostAsync<TokenResponse>(Routes.Refresh, new RefreshRequest(user.Tokens.RefreshToken));
        client.AccessToken = renewed.AccessToken;
        _ = await client.GetAsync<WhoAmIResponse>(Routes.WhoAmI);
    }

    [Fact]
    public async Task Tokens_signed_with_the_previous_key_still_work_and_unknown_keys_do_not()
    {
        var user = await TestUser.CreateAsync(factory);

        var accepted = new ApiClient(factory.CreateClient()) { AccessToken = Forge(ApiFactory.PreviousKey, user, factory) };
        _ = await accepted.GetAsync<WhoAmIResponse>(Routes.WhoAmI);

        var current = new ApiClient(factory.CreateClient()) { AccessToken = Forge(ApiFactory.CurrentKey, user, factory) };
        _ = await current.GetAsync<WhoAmIResponse>(Routes.WhoAmI);

        var forged = new ApiClient(factory.CreateClient()) { AccessToken = Forge("some-other-key-that-is-long-enough-0123456789", user, factory) };
        await forged.ExpectAsync(HttpMethod.Get, Routes.WhoAmI, 401, ErrorCodes.Unauthorized);
    }

    [Fact]
    public async Task Clients_below_the_minimum_version_get_426_with_the_minimum()
    {
        var client = new ApiClient(factory.CreateClient()) { ClientVersionHeader = "0.0.0" };
        var problem = await client.ExpectAsync(HttpMethod.Post, Routes.Login, 426, ErrorCodes.ClientTooOld, new LoginRequest("a@test.local", "x"));
        Assert.Equal("0.0.1", problem.MinimumClientVersion);

        client.ClientVersionHeader = null;
        await client.ExpectAsync(HttpMethod.Post, Routes.Login, 426, ErrorCodes.ClientTooOld, new LoginRequest("a@test.local", "x"));

        // The minimum itself, a released version above it, and a pre-release build all get past the check.
        foreach (var accepted in new[] { "0.0.1", "0.0.2", "0.2.0-beta.1+abc" })
        {
            client.ClientVersionHeader = accepted;
            await client.ExpectAsync(HttpMethod.Post, Routes.Login, 401, ErrorCodes.InvalidCredentials, new LoginRequest("a@test.local", "x"));
        }
    }

    [Fact]
    public async Task Rate_limiting_answers_429_with_retry_after()
    {
        await using var limited = new ApiFactory(new Dictionary<string, string?> { ["Drive:RateLimit:AnonymousPermitPerMinute"] = "3" });
        await ((IAsyncLifetime)limited).InitializeAsync();
        var client = new ApiClient(limited.CreateClient());

        for (var i = 0; i < 3; i++)
        {
            await client.ExpectAsync(HttpMethod.Post, Routes.Login, 401, ErrorCodes.InvalidCredentials, new LoginRequest("a@test.local", "x"));
        }

        using var response = await client.SendAsync(HttpMethod.Post, Routes.Login, new LoginRequest("a@test.local", "x"));
        Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
        Assert.True(response.Headers.RetryAfter is not null);
        var problem = await ApiClient.ReadAsync<ApiProblem>(response);
        Assert.Equal(ErrorCodes.RateLimited, problem.Code);
        Assert.True(problem.RetryAfterSeconds >= 1);
    }

    [Fact]
    public async Task Rate_limits_are_per_user_and_device()
    {
        await using var limited = new ApiFactory(new Dictionary<string, string?> { ["Drive:RateLimit:PermitPerMinute"] = "6" });
        await ((IAsyncLifetime)limited).InitializeAsync();
        var busy = await TestUser.CreateAsync(limited);
        var quiet = await TestUser.CreateAsync(limited);

        var statuses = new List<HttpStatusCode>();
        for (var i = 0; i < 10; i++)
        {
            using var response = await busy.Client.SendAsync(HttpMethod.Get, Routes.Mounts);
            statuses.Add(response.StatusCode);
        }

        Assert.Contains(HttpStatusCode.TooManyRequests, statuses);
        _ = await quiet.Client.GetAsync<Drive.Contracts.Mounts.MountList>(Routes.Mounts);
    }

    private static string Forge(string key, TestUser user, ApiFactory factory)
    {
        var bytes = Encoding.UTF8.GetBytes(key);
        return new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Subject = new ClaimsIdentity([
                new Claim("sub", user.UserId.ToString()),
                new Claim("device", user.DeviceId.ToString()),
            ]),
            Issuer = "drive-api",
            Audience = "drive",
            IssuedAt = factory.Clock.GetUtcNow().UtcDateTime,
            NotBefore = factory.Clock.GetUtcNow().UtcDateTime,
            Expires = factory.Clock.GetUtcNow().UtcDateTime.AddMinutes(5),
            SigningCredentials = new SigningCredentials(new SymmetricSecurityKey(bytes), SecurityAlgorithms.HmacSha256),
        });
    }
}
