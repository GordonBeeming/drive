using Drive.Api.Tests.Infrastructure;
using Drive.Contracts;
using Drive.Contracts.Mounts;
using Drive.Contracts.Nodes;
using Drive.Sync.Rules;

namespace Drive.EndToEnd.Tests.Harness;

/// <summary>
/// Two people and their machines around one shared mount: Alice owns it and works on machine A, Bob is a
/// writer on it and works on machine B. Both daemons are attached and caught up when this returns.
/// </summary>
public sealed class Scenario : IAsyncDisposable
{
    private Scenario(E2EHost host, TestUser alice, TestUser bob, MountInfo mount, Machine a, Machine b)
    {
        Host = host;
        Alice = alice;
        Bob = bob;
        Mount = mount;
        A = a;
        B = b;
    }

    public E2EHost Host { get; }

    public TestUser Alice { get; }

    public TestUser Bob { get; }

    public MountInfo Mount { get; }

    public Machine A { get; }

    public Machine B { get; }

    public static async Task<Scenario> StartAsync(
        E2EHost host,
        RuleSet? rules = null,
        Action<Drive.Sync.DriveSyncOptions>? tweak = null)
    {
        var alice = await TestUser.CreateAsync(host.Api, "alice");
        var bob = await TestUser.CreateAsync(host.Api, "bob");
        var mount = await alice.CreateMountAsync("shared");
        await alice.ShareAsync(mount, bob, MountRole.Writer);

        var a = new Machine(host, alice, "a", tweak);
        var b = new Machine(host, bob, "b", tweak);
        try
        {
            await a.StartAsync();
            await b.StartAsync();
            await a.AttachAsync(mount, rules);
            await b.AttachAsync(mount, rules);
            await Task.WhenAll(a.Daemon.WaitUntilReadyAsync(CancellationToken.None), b.Daemon.WaitUntilReadyAsync(CancellationToken.None));
        }
        catch
        {
            await a.DisposeAsync();
            await b.DisposeAsync();
            throw;
        }

        return new Scenario(host, alice, bob, mount, a, b);
    }

    // ---- the server's view, read through the API as the owner ----

    /// <summary>Finds a node by mount-relative path, or null.</summary>
    public async Task<NodeInfo?> FindAsync(string path)
    {
        var current = await Alice.Client.GetAsync<NodeInfo>(Routes.Node(Mount.RootNodeId));
        foreach (var segment in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            var next = (await ChildrenAsync(current.Id)).FirstOrDefault(c => c.Name == segment);
            if (next is null)
            {
                return null;
            }

            current = next;
        }

        return current;
    }

    public async Task<List<NodeInfo>> ChildrenAsync(NodeId folder)
    {
        var all = new List<NodeInfo>();
        string? cursor = null;
        do
        {
            using var response = await Alice.Client.SendAsync(HttpMethod.Get, Routes.NodeChildren(folder, cursor, DriveLimits.PageSize));
            if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                // Raised as the contract's error so a walk can skip a folder deleted while it was being listed; the
                // generic helper fails the test outright on any unexpected status.
                throw new Drive.Contracts.Errors.DriveApiException(Drive.Contracts.Errors.ApiProblem.For(Drive.Contracts.Errors.ErrorCodes.NotFound));
            }

            await Drive.Api.Tests.Infrastructure.ApiClient.EnsureAsync(response, System.Net.HttpStatusCode.OK);
            var page = await Drive.Api.Tests.Infrastructure.ApiClient.ReadAsync<NodePage>(response);
            all.AddRange(page.Items);
            cursor = page.NextCursor;
        }
        while (cursor is not null);

        return all;
    }

    /// <summary>Every file under a folder, with its path, depth first.</summary>
    public async Task<List<(string Path, NodeInfo Node)>> FilesUnderAsync(string folderPath = "")
    {
        var start = folderPath.Length == 0 ? await Alice.Client.GetAsync<NodeInfo>(Routes.Node(Mount.RootNodeId)) : await FindAsync(folderPath);
        var files = new List<(string, NodeInfo)>();
        if (start is null)
        {
            return files;
        }

        var stack = new Stack<(string Path, NodeInfo Node)>();
        stack.Push((folderPath, start));
        while (stack.Count > 0)
        {
            var (path, node) = stack.Pop();
            List<NodeInfo> children;
            try
            {
                children = await ChildrenAsync(node.Id);
            }
            catch (Drive.Contracts.Errors.DriveApiException ex) when (ex.Code == Drive.Contracts.Errors.ErrorCodes.NotFound)
            {
                // The folder was deleted between listing its parent and listing it.
                continue;
            }

            foreach (var child in children)
            {
                var childPath = path.Length == 0 ? child.Name : path + "/" + child.Name;
                if (child.Kind == NodeKind.Folder)
                {
                    stack.Push((childPath, child));
                }
                else
                {
                    files.Add((childPath, child));
                }
            }
        }

        return files;
    }

    public async Task<long> VersionOfAsync(string path) => (await FindAsync(path))?.Version?.Number ?? 0;

    /// <summary>The whole content of a file's current version, assembled from its chunks as the API serves them.</summary>
    public async Task<byte[]> ServerContentAsync(string path)
    {
        var node = await FindAsync(path) ?? throw new InvalidOperationException($"{path} is not on the server.");
        var list = await Alice.Client.GetAsync<VersionChunkList>(Routes.VersionChunks(node.Version!.Id));
        using var buffer = new MemoryStream();
        foreach (var chunk in list.Chunks)
        {
            using var response = await Alice.Client.SendAsync(HttpMethod.Get, Routes.MountChunk(Mount.Id, chunk.Hash));
            buffer.Write(await response.Content.ReadAsByteArrayAsync());
        }

        return buffer.ToArray();
    }

    public int VersionRows(string nodeId) =>
        Host.Api.WithDb(db => db.FileVersions.Count(v => v.NodeId == Guid.Parse(nodeId)));

    public async ValueTask DisposeAsync()
    {
        await A.DisposeAsync();
        await B.DisposeAsync();
    }
}
