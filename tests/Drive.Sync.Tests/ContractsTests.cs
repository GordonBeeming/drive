using System.Reflection;
using System.Text.Json;
using Drive.Contracts;
using Drive.Contracts.Auth;
using Drive.Contracts.Client;
using Drive.Contracts.Errors;
using Drive.Contracts.Mounts;
using Drive.Contracts.Nodes;
using Drive.Contracts.Sync;

namespace Drive.Sync.Tests;

public sealed class ContractsTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 3, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Content_hash_accepts_only_lowercase_hex_of_the_right_length()
    {
        var hash = ContentHash.Compute("abc"u8);

        Assert.Equal("ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad", hash.Hex);
        Assert.False(ContentHash.TryFromHex(hash.Hex.ToUpperInvariant(), out _));
        Assert.False(ContentHash.TryFromHex(hash.Hex[..63], out _));
        Assert.False(ContentHash.TryFromHex(null, out _));
    }

    [Fact]
    public void Content_hash_round_trips_through_raw_bytes()
    {
        var hash = ContentHash.Compute("abc"u8);
        var raw = new byte[ContentHash.ByteLength];
        hash.CopyTo(raw);

        Assert.Equal(hash, ContentHash.FromBytes(raw));
    }

    [Fact]
    public void Intent_request_round_trips_through_the_source_generated_context()
    {
        var chunk = new ChunkRef(ContentHash.Compute("abc"u8), 3);
        var request = new DeclareIntentRequest(UploadSessionId.New(), 2, chunk.Hash, 3, [chunk]);

        var json = JsonSerializer.Serialize(request, DriveJsonContext.Default.DeclareIntentRequest);
        var back = JsonSerializer.Deserialize(json, DriveJsonContext.Default.DeclareIntentRequest);

        Assert.NotNull(back);
        Assert.Equal(request.UploadSessionId, back.UploadSessionId);
        Assert.Equal(request.Chunks, back.Chunks);
        Assert.Contains("\"uploadSessionId\"", json, StringComparison.Ordinal);
    }

    [Fact]
    public void Change_serialises_enums_as_strings_and_omits_nulls()
    {
        var change = new Change(
            7, ChangeKind.LeaseRevoked, NodeId.New(), null, null, null, null, DeviceId.New(), DeviceId.New(), Now);

        var json = JsonSerializer.Serialize(change, DriveJsonContext.Default.Change);

        Assert.DoesNotContain("parentId", json, StringComparison.Ordinal);
        Assert.Contains("\"kind\":\"", json, StringComparison.Ordinal);
        Assert.DoesNotContain("\"kind\":4", json, StringComparison.Ordinal);
        Assert.Equal(change, JsonSerializer.Deserialize(json, DriveJsonContext.Default.Change));
    }

    [Fact]
    public void Problem_for_a_code_carries_the_catalog_status_and_type()
    {
        var problem = ApiProblem.For(ErrorCodes.PendingUpload, "Another device is uploading.", "/v1/nodes/x/lease");

        Assert.Equal(409, problem.Status);
        Assert.Equal("urn:drive:error:pending_upload", problem.Type);

        var json = JsonSerializer.Serialize(problem, DriveJsonContext.Default.ApiProblem);
        Assert.Contains("\"code\":\"pending_upload\"", json, StringComparison.Ordinal);
    }

    [Fact]
    public void Every_error_code_constant_is_in_the_catalog()
    {
        var constants = typeof(ErrorCodes)
            .GetFields(BindingFlags.Public | BindingFlags.Static)
            .Select(field => (string)field.GetRawConstantValue()!)
            .ToList();

        Assert.Equal(constants.Order(), ErrorCatalog.Codes.Order());
    }

    [Fact]
    public void Every_route_is_under_the_v1_prefix_or_is_a_health_endpoint()
    {
        var routes = typeof(Routes)
            .GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(field => field.IsLiteral && field.Name != nameof(Routes.Prefix))
            .Select(field => (string)field.GetRawConstantValue()!)
            .ToList();

        Assert.NotEmpty(routes);
        Assert.All(routes, route =>
            Assert.True(route.StartsWith("/v1/", StringComparison.Ordinal) || route is "/health" or "/alive", route));
    }

    [Fact]
    public void Route_builders_fill_templates_and_query_strings()
    {
        var mount = MountId.New();
        var node = NodeId.New();

        Assert.Equal($"/v1/mounts/{mount}/changes?since=42&limit=500", Routes.MountChanges(mount, 42, 500));
        Assert.Equal($"/v1/mounts/{mount}/changes?since=0", Routes.MountChanges(mount, 0));
        Assert.Equal($"/v1/nodes/{node}/children", Routes.NodeChildren(node));
        Assert.Equal($"/v1/nodes/{node}/children?cursor=a%2Bb", Routes.NodeChildren(node, "a+b"));
    }

    [Fact]
    public void Ids_round_trip_as_route_values_and_json()
    {
        var id = NodeId.New();

        Assert.True(NodeId.TryParse(id.ToString(), null, out var parsed));
        Assert.Equal(id, parsed);
        Assert.False(NodeId.TryParse("not-a-guid", null, out _));

        var json = JsonSerializer.Serialize(new CreateNodeRequest(id, NodeId.New(), "a.txt", NodeKind.File), DriveJsonContext.Default.CreateNodeRequest);
        Assert.Contains($"\"id\":\"{id}\"", json, StringComparison.Ordinal);
    }

    [Fact]
    public void Limits_match_the_agreed_values()
    {
        Assert.Equal(500, DriveLimits.PageSize);
        Assert.Equal(256 * 1024, DriveLimits.ChunkMinBytes);
        Assert.Equal(1024 * 1024, DriveLimits.ChunkAverageBytes);
        Assert.Equal(4 * 1024 * 1024, DriveLimits.ChunkMaxBytes);
        Assert.Equal(8 * 1024 * 1024, DriveLimits.RequestMaxBytes);
        Assert.Equal(50_000, DriveLimits.ChunkListMax);
        Assert.Equal(1_000, DriveLimits.LeaseBatchMax);
        Assert.Equal(25, DriveLimits.LongPollSeconds);
    }

    [Fact]
    public void Every_dto_namespace_type_is_registered_in_the_json_context()
    {
        var dtoNamespaces = new[]
        {
            "Drive.Contracts.Auth", "Drive.Contracts.Mounts", "Drive.Contracts.Nodes", "Drive.Contracts.Sync",
        };

        var missing = typeof(DriveJsonContext).Assembly.GetTypes()
            .Where(type => type is { IsClass: true, IsSealed: true, IsAbstract: false }
                           && type.Namespace is not null
                           && dtoNamespaces.Contains(type.Namespace)
                           && type.GetCustomAttribute<System.Runtime.CompilerServices.CompilerGeneratedAttribute>() is null
                           && DriveJsonContext.Default.GetTypeInfo(type) is null)
            .Select(type => type.FullName)
            .ToList();

        Assert.Empty(missing);
    }

    [Fact]
    public void Client_interface_has_a_method_for_each_endpoint_family()
    {
        var methods = typeof(IDriveApi).GetMethods().Select(method => method.Name).ToHashSet();

        Assert.Superset(
            new HashSet<string>
            {
                "LoginAsync", "RefreshAsync", "LogoutAsync", "WhoAmIAsync", "CreateUserAsync",
                "RegisterDeviceAsync", "CreateMountAsync", "ListMountsAsync", "GetMountAsync", "ShareMountAsync",
                "CreateNodeAsync", "GetNodeAsync", "ListChildrenAsync", "UpdateNodeAsync", "DeleteNodeAsync",
                "GetChangesAsync", "RequestLeaseAsync", "RequestLeasesAsync", "RenewLeaseAsync", "RenewLeasesAsync", "ReleaseLeaseAsync", "UnlockAsync",
                "DeclareIntentAsync", "UploadChunksAsync", "CommitUploadAsync", "GetVersionChunksAsync", "OpenChunkAsync",
            },
            methods);
    }

    [Fact]
    public void Environment_variable_names_are_distinct_and_prefixed()
    {
        Assert.Equal(DriveEnvironment.All.Count, DriveEnvironment.All.Distinct().Count());
        Assert.All(DriveEnvironment.All, name => Assert.StartsWith("DRIVE_", name, StringComparison.Ordinal));
    }

    [Fact]
    public void Mount_role_values_are_ordered_by_privilege()
    {
        Assert.True(MountRole.Owner > MountRole.Writer);
        Assert.True(MountRole.Writer > MountRole.Reader);
        Assert.NotNull(new LoginRequest("a@b.c", "x"));
    }
}
