using Drive.Contracts;
using Drive.Contracts.Auth;
using Drive.Contracts.Mounts;
using Drive.Contracts.Nodes;

namespace Drive.Cli.Tests.Support;

public static class Samples
{
    /// <summary>The address the test clients and harnesses talk to, which stored tokens are bound to.</summary>
    public const string ApiUrl = "http://localhost:5000";

    public static readonly DateTimeOffset Now = new(2026, 12, 1, 3, 0, 0, TimeSpan.Zero);

    public static TokenResponse Tokens(string access, string refresh, DateTimeOffset? expires = null, DeviceId? device = null) =>
        new(access, refresh, expires ?? Now.AddMinutes(15), 900, UserId.New(), device);

    public static MountInfo Mount(string name, MountRole role = MountRole.Owner) =>
        new(MountId.New(), name, NodeId.New(), role, 0, Now);

    public static NodeInfo Folder(MountInfo mount, NodeId? parent, string name, NodeId? id = null) =>
        new(id ?? NodeId.New(), mount.Id, parent, name, NodeKind.Folder, null, Now);

    public static NodeInfo File(MountInfo mount, NodeId parent, string name, long size = 10) =>
        new(NodeId.New(), mount.Id, parent, name, NodeKind.File, Version(size), Now);

    private static VersionInfo Version(long size) =>
        new(VersionId.New(), NodeId.New(), 1, ContentHash.Compute(new byte[] { 1 }), size, DeviceId.New(), Now);
}

/// <summary>A clock the test moves by hand. Timers still use real time, so delays of zero are the only ones tests use.</summary>
public sealed class ManualClock(DateTimeOffset start) : TimeProvider
{
    public DateTimeOffset Current { get; set; } = start;

    public override DateTimeOffset GetUtcNow() => Current;
}
