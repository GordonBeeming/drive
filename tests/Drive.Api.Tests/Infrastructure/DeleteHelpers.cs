using System.Net;
using Drive.Contracts;
using Drive.Contracts.Nodes;

namespace Drive.Api.Tests.Infrastructure;

/// <summary>
/// Deletes through the checked route the way a client does: look at the node (and everything beneath a folder), then
/// send what was seen. There is no other way to delete.
/// </summary>
public static class DeleteHelpers
{
    /// <summary>The request a caller that has just listed the node would send. A node that cannot be read gets the plainest request, so the server's own answer is what is observed.</summary>
    public static async Task<DeleteNodeRequest> ObservedAsync(this ApiClient client, NodeId id)
    {
        using var response = await client.SendAsync(HttpMethod.Get, Routes.Node(id));
        if (response.StatusCode != HttpStatusCode.OK)
        {
            return new DeleteNodeRequest(false, ExpectedVersion: 0);
        }

        var node = await ApiClient.ReadAsync<NodeInfo>(response);
        if (node.Kind == NodeKind.File)
        {
            return new DeleteNodeRequest(false, ExpectedVersion: node.Version?.Number ?? 0);
        }

        var below = new List<(NodeId, long)>();
        var pending = new Queue<NodeId>([id]);
        while (pending.Count > 0)
        {
            string? cursor = null;
            var folder = pending.Dequeue();
            do
            {
                var page = await client.GetAsync<NodePage>(Routes.NodeChildren(folder, cursor));
                foreach (var child in page.Items)
                {
                    below.Add((child.Id, child.Kind == NodeKind.File ? child.Version?.Number ?? 0 : 0));
                    if (child.Kind == NodeKind.Folder)
                    {
                        pending.Enqueue(child.Id);
                    }
                }

                cursor = page.NextCursor;
            }
            while (cursor is not null);
        }

        return new DeleteNodeRequest(true, ExpectedDescendantCount: below.Count, ExpectedSubtreeDigest: SubtreeDigest.Compute(below));
    }

    /// <summary>Deletes the node, expecting 204.</summary>
    public static async Task DeleteNodeAsync(this ApiClient client, NodeId id) =>
        await client.NoContentAsync(HttpMethod.Post, Routes.NodeDelete(id), await client.ObservedAsync(id));

    /// <summary>Deletes the node, expecting the given refusal.</summary>
    public static async Task ExpectDeleteAsync(this ApiClient client, NodeId id, int status, string code) =>
        await client.ExpectAsync(HttpMethod.Post, Routes.NodeDelete(id), status, code, await client.ObservedAsync(id));
}
