using Drive.Contracts;
using Drive.Contracts.Mounts;
using Drive.Contracts.Nodes;
using Drive.Contracts.Sync;

namespace Drive.Api.Data;

/// <summary>Row to contract DTO conversions, in one place so the wire shape cannot drift between routes.</summary>
public static class Mapping
{
    public static VersionInfo ToInfo(this FileVersion v) => new(
        VersionId.From(v.Id),
        NodeId.From(v.NodeId),
        v.Number,
        ContentHash.FromHex(v.Sha256),
        v.Size,
        DeviceId.From(v.DeviceId),
        v.CreatedAt);

    public static NodeInfo ToInfo(this Node n, FileVersion? version) => new(
        NodeId.From(n.Id),
        MountId.From(n.MountId),
        n.ParentId is { } p ? NodeId.From(p) : null,
        n.Name,
        n.Kind,
        version?.ToInfo(),
        n.UpdatedAt);

    public static MountInfo ToInfo(this Mount m, MountRole role) => new(
        MountId.From(m.Id),
        m.Name,
        NodeId.From(m.RootNodeId),
        role,
        m.HeadSeq,
        m.CreatedAt);

    public static Change ToChange(this ChangeRow c) => new(
        c.Seq,
        c.Kind,
        c.NodeId is { } n ? NodeId.From(n) : null,
        c.ParentId is { } p ? NodeId.From(p) : null,
        c.Name,
        c.NodeKind,
        c.VersionId is { } vid && c.NodeId is { } nid
            ? new VersionInfo(
                VersionId.From(vid),
                NodeId.From(nid),
                c.VersionNumber ?? 0,
                ContentHash.FromHex(c.VersionSha256 ?? string.Empty),
                c.VersionSize ?? 0,
                DeviceId.From(c.VersionDeviceId ?? c.OriginDeviceId),
                c.VersionCreatedAt ?? c.At)
            : null,
        DeviceId.From(c.OriginDeviceId),
        c.TargetDeviceId is { } t ? DeviceId.From(t) : null,
        c.At,
        c.LeaseGeneration);

    public static string[] ToHex(this IEnumerable<ContentHash> hashes) => hashes.Select(h => h.Hex).ToArray();
}
