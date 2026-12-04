using System.Net;
using System.Text;
using Drive.Api.Infrastructure;
using Drive.Api.Tests.Infrastructure;
using Drive.Contracts;
using Drive.Contracts.Auth;
using Drive.Contracts.Errors;
using Drive.Contracts.Mounts;
using Drive.Contracts.Nodes;
using Drive.Contracts.Sync;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Drive.Api.Tests;

/// <summary>Rate limiting, refresh grace, folded names and retryable races.</summary>
public sealed class ReviewTwoTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    private static async Task<ApiFactory> StartAsync(Dictionary<string, string?> settings)
    {
        var f = new ApiFactory(settings);
        await ((IAsyncLifetime)f).InitializeAsync();
        return f;
    }

    private static ApiClient ClientFrom(ApiFactory f, string? address)
    {
        var client = new ApiClient(f.CreateClient());
        if (address is not null)
        {
            client.Http.DefaultRequestHeaders.Add(ClientAddress.TunnelHeader, address);
        }

        return client;
    }

    private static Task<ApiProblem> BadLoginAsync(ApiClient client) =>
        client.ExpectAsync(HttpMethod.Post, Routes.Login, 401, ErrorCodes.InvalidCredentials, new LoginRequest("nobody@test.local", "x"));

    // ---- H4: rate limiting ----

    [Fact]
    public async Task Behind_a_trusted_tunnel_each_client_address_has_its_own_login_bucket()
    {
        await using var f = await StartAsync(new()
        {
            ["Drive:RateLimit:AnonymousPermitPerMinute"] = "3",
            ["Drive:RateLimit:TrustedProxies:0"] = "0.0.0.0/0",
        });
        var one = ClientFrom(f, "203.0.113.1");
        var two = ClientFrom(f, "203.0.113.2");

        for (var i = 0; i < 3; i++)
        {
            await BadLoginAsync(one);
        }

        await one.ExpectAsync(HttpMethod.Post, Routes.Login, 429, ErrorCodes.RateLimited, new LoginRequest("a@test.local", "x"));
        await BadLoginAsync(two);
    }

    [Fact]
    public async Task The_tunnel_header_is_ignored_from_a_peer_that_is_not_trusted()
    {
        // A proxy list is configured, and this peer (the in-memory request, 0.0.0.0) is not in it.
        await using var f = await StartAsync(new()
        {
            ["Drive:RateLimit:AnonymousPermitPerMinute"] = "3",
            ["Drive:RateLimit:TrustedProxies:0"] = "10.0.0.0/24",
        });

        // Every request names a different address, and still shares one bucket.
        for (var i = 0; i < 3; i++)
        {
            await BadLoginAsync(ClientFrom(f, $"203.0.113.{10 + i}"));
        }

        await ClientFrom(f, "203.0.113.99").ExpectAsync(HttpMethod.Post, Routes.Login, 429, ErrorCodes.RateLimited, new LoginRequest("a@test.local", "x"));
    }

    [Fact]
    public async Task A_flood_of_logins_does_not_stop_refresh_and_a_lapsed_token_does_not_draw_from_the_login_budget()
    {
        // Creating the user takes two logins of the ten allowed; the rest are spent below.
        await using var f = await StartAsync(new() { ["Drive:RateLimit:AnonymousPermitPerMinute"] = "10" });
        var user = await TestUser.CreateAsync(f);
        var anonymous = ClientFrom(f, null);

        // Requests that need a token and arrive without a valid one are the ordinary 401 before a refresh.
        var lapsed = ClientFrom(f, null);
        lapsed.AccessToken = "lapsed";
        for (var i = 0; i < 12; i++)
        {
            await lapsed.ExpectAsync(HttpMethod.Get, Routes.Mounts, 401, ErrorCodes.Unauthorized);
        }

        for (var i = 0; i < 8; i++)
        {
            await BadLoginAsync(anonymous);
        }

        await anonymous.ExpectAsync(HttpMethod.Post, Routes.Login, 429, ErrorCodes.RateLimited, new LoginRequest("a@test.local", "x"));
        var renewed = await anonymous.PostAsync<TokenResponse>(Routes.Refresh, new RefreshRequest(user.Tokens.RefreshToken));
        Assert.NotEmpty(renewed.AccessToken);
    }

    [Fact]
    public async Task Refresh_is_limited_per_presented_token()
    {
        await using var f = await StartAsync(new() { ["Drive:RateLimit:RefreshPermitPerToken"] = "2" });
        var client = ClientFrom(f, null);

        await client.ExpectAsync(HttpMethod.Post, Routes.Refresh, 401, ErrorCodes.Unauthorized, new RefreshRequest("one-token"));
        await client.ExpectAsync(HttpMethod.Post, Routes.Refresh, 401, ErrorCodes.Unauthorized, new RefreshRequest("one-token"));
        await client.ExpectAsync(HttpMethod.Post, Routes.Refresh, 429, ErrorCodes.RateLimited, new RefreshRequest("one-token"));

        // Another token is another bucket.
        await client.ExpectAsync(HttpMethod.Post, Routes.Refresh, 401, ErrorCodes.Unauthorized, new RefreshRequest("another-token"));
    }

    [Fact]
    public void The_authenticated_limit_leaves_room_for_a_bulk_sync()
    {
        var defaults = new RateLimitOptions();
        Assert.True(defaults.PermitPerMinute >= 3000);
        Assert.True(defaults.UnauthenticatedPermitPerMinute > defaults.AnonymousPermitPerMinute * 10);
    }

    // ---- H5: refresh grace ----

    [Fact]
    public async Task A_rotated_token_shown_again_inside_the_grace_gets_the_same_successor_and_later_reuse_revokes_the_family()
    {
        var user = await TestUser.CreateAsync(factory);
        var client = new ApiClient(factory.CreateClient());
        var first = user.Tokens.RefreshToken;
        var second = await client.PostAsync<TokenResponse>(Routes.Refresh, new RefreshRequest(first));

        // The response was lost: the device presents the old token again and is given the successor it was given before,
        // so the family stays one chain that reuse detection can follow.
        var retry = await client.PostAsync<TokenResponse>(Routes.Refresh, new RefreshRequest(first));
        Assert.Equal(second.RefreshToken, retry.RefreshToken);
        Assert.Equal(user.DeviceId, retry.DeviceId);

        // And that token refreshes onward as usual.
        var third = await client.PostAsync<TokenResponse>(Routes.Refresh, new RefreshRequest(second.RefreshToken));

        // A second process that is slow and still holds the first token is given the newest live token of the chain.
        var late = await client.PostAsync<TokenResponse>(Routes.Refresh, new RefreshRequest(first));
        Assert.Equal(third.RefreshToken, late.RefreshToken);
        Assert.Equal(1, factory.WithDb(db => db.RefreshTokens.Count(t => t.UserId == user.UserId.Value && t.DeviceId == user.DeviceId.Value && t.UsedAt == null && t.RevokedAt == null)));

        // Outside the grace the same reuse means the token leaked.
        factory.Clock.Advance(TimeSpan.FromSeconds(61));
        await client.ExpectAsync(HttpMethod.Post, Routes.Refresh, 401, ErrorCodes.Unauthorized, new RefreshRequest(first));
        await client.ExpectAsync(HttpMethod.Post, Routes.Refresh, 401, ErrorCodes.Unauthorized, new RefreshRequest(third.RefreshToken));
    }

    [Fact]
    public async Task The_grace_never_revives_a_family_that_logout_revoked()
    {
        var user = await TestUser.CreateAsync(factory);
        var client = new ApiClient(factory.CreateClient());
        var first = user.Tokens.RefreshToken;
        var second = await client.PostAsync<TokenResponse>(Routes.Refresh, new RefreshRequest(first));

        await client.NoContentAsync(HttpMethod.Post, Routes.Logout, new LogoutRequest(second.RefreshToken));

        await client.ExpectAsync(HttpMethod.Post, Routes.Refresh, 401, ErrorCodes.Unauthorized, new RefreshRequest(first));
        await client.ExpectAsync(HttpMethod.Post, Routes.Refresh, 401, ErrorCodes.Unauthorized, new RefreshRequest(second.RefreshToken));
    }

    // ---- M1: names the same file on macOS ----

    [Fact]
    public async Task Siblings_that_differ_only_by_case_or_unicode_composition_conflict_and_the_name_keeps_its_spelling()
    {
        var user = await TestUser.CreateAsync(factory);
        var mount = await user.CreateMountAsync();
        var composed = "café.txt";
        var decomposed = "café.TXT";

        await user.CreateNodeAsync(mount, mount.RootNodeId, "Readme.md");
        await user.Client.ExpectAsync(
            HttpMethod.Post, Routes.MountNodes(mount.Id), 409, ErrorCodes.NameConflict,
            new CreateNodeRequest(NodeId.New(), mount.RootNodeId, "README.md", NodeKind.File));

        var first = await user.CreateNodeAsync(mount, mount.RootNodeId, composed);
        Assert.Equal(composed, first.Name);
        await user.Client.ExpectAsync(
            HttpMethod.Post, Routes.MountNodes(mount.Id), 409, ErrorCodes.NameConflict,
            new CreateNodeRequest(NodeId.New(), mount.RootNodeId, decomposed, NodeKind.File));

        // Rename and move are held to the same rule; a case-only rename of the node itself is fine.
        var other = await user.CreateNodeAsync(mount, mount.RootNodeId, "other.txt");
        await user.Client.ExpectAsync(HttpMethod.Patch, Routes.Node(other.Id), 409, ErrorCodes.NameConflict, new UpdateNodeRequest("README.MD", null));
        var renamed = await user.Client.SendAsync<NodeInfo>(HttpMethod.Patch, Routes.Node(first.Id), new UpdateNodeRequest("CAFÉ.txt", null));
        Assert.Equal("CAFÉ.txt", renamed.Name);
        var folder = await user.CreateNodeAsync(mount, mount.RootNodeId, "dir", NodeKind.Folder);
        await user.CreateNodeAsync(mount, folder.Id, "OTHER.TXT");
        await user.Client.ExpectAsync(HttpMethod.Patch, Routes.Node(other.Id), 409, ErrorCodes.NameConflict, new UpdateNodeRequest(null, folder.Id));

        // Different folders do not clash, and a deleted name is free again.
        await user.CreateNodeAsync(mount, folder.Id, "readme.md");
        var doomed = await user.CreateNodeAsync(mount, mount.RootNodeId, "Gone.txt");
        await user.Client.DeleteNodeAsync(doomed.Id);
        await user.CreateNodeAsync(mount, mount.RootNodeId, "GONE.txt");
    }

    [Fact]
    public async Task Both_batch_routes_apply_the_folded_name_rule()
    {
        var user = await TestUser.CreateAsync(factory);
        var mount = await user.CreateMountAsync();
        await user.CreateNodeAsync(mount, mount.RootNodeId, "Taken.txt");

        var nodes = await user.Client.PostAsync<BatchCreateNodesResponse>(
            Routes.MountNodesBatch(mount.Id),
            new BatchCreateNodesRequest(
            [
                new CreateNodeRequest(NodeId.New(), mount.RootNodeId, "TAKEN.TXT", NodeKind.File),
                new CreateNodeRequest(NodeId.New(), mount.RootNodeId, "New.txt", NodeKind.File),
                new CreateNodeRequest(NodeId.New(), mount.RootNodeId, "NEW.txt", NodeKind.File),
            ]));
        Assert.Equal([ErrorCodes.NameConflict, null, ErrorCodes.NameConflict], nodes.Items.Select(i => i.ErrorCode));

        var content = TestUser.RandomBytes(100);
        var chunk = new ChunkRef(ContentHash.Compute(content), content.Length);
        BatchIntentItem Item(string name) => new(UploadSessionId.New(), NodeId.New(), new NewFile(mount.RootNodeId, name), 0, chunk.Hash, content.Length, [chunk]);
        var intents = await user.Client.PostAsync<BatchDeclareIntentsResponse>(
            Routes.MountIntentsBatch(mount.Id), new BatchDeclareIntentsRequest([Item("taken.TXT"), Item("fresh.txt"), Item("FRESH.TXT")]));
        Assert.Equal([ErrorCodes.NameConflict, null, ErrorCodes.NameConflict], intents.Items.Select(i => i.ErrorCode));
    }

    [Fact]
    public void The_key_folds_case_and_composition_and_nothing_else()
    {
        Assert.Equal(NodeNames.Key("café"), NodeNames.Key("CAFÉ"));
        Assert.NotEqual(NodeNames.Key("a b"), NodeNames.Key("ab"));
        Assert.NotEqual(NodeNames.Key("file.txt"), NodeNames.Key("file.txt "));
        Assert.Equal("/" + NodeNames.KeyEnd, NodeNames.Key("/"));
        Assert.False(NodeNames.Key("file ").EndsWith(' '), "a key that ends in a space would compare equal to the one without it in SQL");
    }

    // ---- L2: a race is retryable, not a version conflict ----

    [Fact]
    public async Task A_concurrency_exception_answers_a_retryable_code_not_version_conflict()
    {
        var middleware = new ProblemMiddleware(_ => throw new DbUpdateConcurrencyException("race"), NullLogger<ProblemMiddleware>.Instance);
        var context = new DefaultHttpContext();
        context.Response.Body = new MemoryStream();

        await middleware.InvokeAsync(context);

        Assert.Equal(503, context.Response.StatusCode);
        context.Response.Body.Position = 0;
        var problem = System.Text.Json.JsonSerializer.Deserialize(context.Response.Body, DriveJsonContext.Default.ApiProblem)!;
        Assert.Equal(ErrorCodes.ConcurrentUpdate, problem.Code);
        Assert.NotEqual(ErrorCodes.VersionConflict, problem.Code);
        Assert.Equal(1, problem.RetryAfterSeconds);
    }
}
