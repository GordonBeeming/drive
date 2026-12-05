using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

namespace Drive.Api.Data;

/// <summary>
/// The API's database. Queries do not track by default; code that writes opts in with
/// <c>AsTracking()</c>.
/// <para>
/// Migrations follow expand then contract: an older API revision keeps running while the migrator
/// applies a newer one, so a migration only adds (nullable or defaulted columns, new tables, new
/// indexes) and a later release drops what no running revision reads.
/// </para>
/// </summary>
public sealed class DriveDbContext(DbContextOptions<DriveDbContext> options)
    : IdentityUserContext<AppUser, Guid>(options)
{
    /// <summary>Column collation for names and hashes: ordinal, so file names compare exactly as bytes do.</summary>
    public const string OrdinalCollation = "Latin1_General_100_BIN2";

    /// <summary>SQL commands this context has run; read by the logging around a mount write.</summary>
    public int CommandCount { get; set; }

    public DbSet<Device> Devices => Set<Device>();

    public DbSet<DeviceCursor> DeviceCursors => Set<DeviceCursor>();

    public DbSet<Mount> Mounts => Set<Mount>();

    public DbSet<MountMember> MountMembers => Set<MountMember>();

    public DbSet<MembershipAudit> MembershipAudits => Set<MembershipAudit>();

    public DbSet<Node> Nodes => Set<Node>();

    public DbSet<FileVersion> FileVersions => Set<FileVersion>();

    public DbSet<Chunk> Chunks => Set<Chunk>();

    public DbSet<VersionChunk> VersionChunks => Set<VersionChunk>();

    public DbSet<Lease> Leases => Set<Lease>();

    public DbSet<UploadSession> UploadSessions => Set<UploadSession>();

    public DbSet<UploadSessionChunk> UploadSessionChunks => Set<UploadSessionChunk>();

    public DbSet<ChangeRow> Changes => Set<ChangeRow>();

    public DbSet<RefreshToken> RefreshTokens => Set<RefreshToken>();

    public DbSet<PendingBlobDelete> PendingBlobDeletes => Set<PendingBlobDelete>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        base.OnModelCreating(b);

        b.Entity<AppUser>(e =>
        {
            e.ToTable("Users");
            e.Property(u => u.CreatedAt);
        });
        b.Entity<IdentityUserClaim<Guid>>().ToTable("UserClaims");
        b.Entity<IdentityUserLogin<Guid>>().ToTable("UserLogins");
        b.Entity<IdentityUserToken<Guid>>().ToTable("UserTokens");

        b.Entity<Device>(e =>
        {
            e.HasKey(d => d.Id);
            e.Property(d => d.Name).HasMaxLength(Contracts.DriveLimits.DeviceNameMaxLength);
            e.Property(d => d.Platform).HasMaxLength(50);
            e.HasIndex(d => d.UserId);
            e.HasOne<AppUser>().WithMany().HasForeignKey(d => d.UserId).OnDelete(DeleteBehavior.Restrict);
        });

        b.Entity<DeviceCursor>(e =>
        {
            e.HasKey(c => new { c.DeviceId, c.MountId });
            e.HasIndex(c => c.MountId);
            e.HasOne<Device>().WithMany().HasForeignKey(c => c.DeviceId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<Mount>().WithMany().HasForeignKey(c => c.MountId).OnDelete(DeleteBehavior.Restrict);
        });

        b.Entity<Mount>(e =>
        {
            e.HasKey(m => m.Id);
            e.Property(m => m.Name).HasMaxLength(Contracts.DriveLimits.MountNameMaxLength);
            e.HasOne<AppUser>().WithMany().HasForeignKey(m => m.CreatedByUserId).OnDelete(DeleteBehavior.Restrict);
        });

        b.Entity<MountMember>(e =>
        {
            e.HasKey(m => new { m.MountId, m.UserId });
            e.HasIndex(m => m.UserId);
            e.Property(m => m.Role).HasConversion<int>();
            e.HasOne<Mount>().WithMany().HasForeignKey(m => m.MountId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<AppUser>().WithMany().HasForeignKey(m => m.UserId).OnDelete(DeleteBehavior.Restrict);
        });

        b.Entity<MembershipAudit>(e =>
        {
            e.HasKey(a => a.Id);
            e.Property(a => a.Action).HasMaxLength(20);
            e.Property(a => a.OldRole).HasConversion<int?>();
            e.Property(a => a.NewRole).HasConversion<int?>();
            e.HasIndex(a => new { a.MountId, a.At });
            e.HasOne<Mount>().WithMany().HasForeignKey(a => a.MountId).OnDelete(DeleteBehavior.Restrict);
        });

        b.Entity<Node>(e =>
        {
            e.HasKey(n => n.Id);
            e.Property(n => n.Name).HasMaxLength(Contracts.DriveLimits.NodeNameMaxLength).UseCollation(OrdinalCollation);
            e.Property(n => n.NameKey).HasMaxLength(510).UseCollation(OrdinalCollation);
            e.Property(n => n.Kind).HasConversion<int>();
            e.Property(n => n.RowVersion).IsRowVersion();

            // Unique among live siblings only: a deleted node keeps its row until the sweep purges it
            // and must not block reuse of its name.
            e.HasIndex(n => new { n.MountId, n.ParentId, n.NameKey })
                .IsUnique()
                .HasFilter("[DeletedAt] IS NULL");
            e.HasIndex(n => n.ParentId);

            e.HasOne<Mount>().WithMany().HasForeignKey(n => n.MountId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<Node>().WithMany().HasForeignKey(n => n.ParentId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne(n => n.CurrentVersion).WithMany().HasForeignKey(n => n.CurrentVersionId).OnDelete(DeleteBehavior.Restrict);
        });

        b.Entity<FileVersion>(e =>
        {
            e.HasKey(v => v.Id);
            e.Property(v => v.Sha256).HasMaxLength(64).IsFixedLength().IsUnicode(false).UseCollation(OrdinalCollation);
            e.HasIndex(v => new { v.NodeId, v.CreatedAt });
            e.HasIndex(v => new { v.NodeId, v.Number }).IsUnique();
            e.HasOne<Node>().WithMany().HasForeignKey(v => v.NodeId).OnDelete(DeleteBehavior.Restrict);
        });

        b.Entity<Chunk>(e =>
        {
            e.HasKey(c => c.Id);
            e.Property(c => c.Sha256).HasMaxLength(64).IsFixedLength().IsUnicode(false).UseCollation(OrdinalCollation);
            e.HasIndex(c => new { c.MountId, c.Sha256 }).IsUnique();
            e.HasOne<Mount>().WithMany().HasForeignKey(c => c.MountId).OnDelete(DeleteBehavior.Restrict);
        });

        b.Entity<VersionChunk>(e =>
        {
            e.HasKey(c => new { c.VersionId, c.Ordinal });
            e.HasIndex(c => c.ChunkId);
            e.HasOne<FileVersion>().WithMany().HasForeignKey(c => c.VersionId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<Chunk>().WithMany().HasForeignKey(c => c.ChunkId).OnDelete(DeleteBehavior.Restrict);
        });

        b.Entity<Lease>(e =>
        {
            e.HasKey(l => l.NodeId);
            e.Property(l => l.State).HasConversion<int>();
            e.HasIndex(l => l.ExpiresAt);
            e.HasIndex(l => l.DeviceId);
            e.HasOne<Node>().WithOne().HasForeignKey<Lease>(l => l.NodeId).OnDelete(DeleteBehavior.Restrict);
        });

        b.Entity<UploadSession>(e =>
        {
            e.HasKey(s => s.Id);
            e.Property(s => s.Sha256).HasMaxLength(64).IsFixedLength().IsUnicode(false);
            e.Property(s => s.State).HasConversion<int>();
            e.HasIndex(s => s.ExpiresAt);
            e.HasIndex(s => new { s.NodeId, s.State });
            e.HasIndex(s => new { s.MountId, s.DeviceId, s.State });
            e.HasOne<Node>().WithMany().HasForeignKey(s => s.NodeId).OnDelete(DeleteBehavior.Restrict);
        });

        b.Entity<UploadSessionChunk>(e =>
        {
            e.HasKey(c => new { c.SessionId, c.Ordinal });
            e.Property(c => c.Sha256).HasMaxLength(64).IsFixedLength().IsUnicode(false).UseCollation(OrdinalCollation);
            e.HasIndex(c => c.Sha256);
            e.HasOne<UploadSession>().WithMany().HasForeignKey(c => c.SessionId).OnDelete(DeleteBehavior.Restrict);
        });

        b.Entity<ChangeRow>(e =>
        {
            e.ToTable("Changes");
            e.HasKey(c => new { c.MountId, c.Seq });
            e.Property(c => c.Seq).ValueGeneratedNever();
            e.Property(c => c.Kind).HasConversion<int>();
            e.Property(c => c.NodeKind).HasConversion<int?>();
            e.Property(c => c.Name).HasMaxLength(Contracts.DriveLimits.NodeNameMaxLength);
            e.Property(c => c.VersionSha256).HasMaxLength(64).IsFixedLength().IsUnicode(false);
            e.HasOne<Mount>().WithMany().HasForeignKey(c => c.MountId).OnDelete(DeleteBehavior.Restrict);
        });

        b.Entity<PendingBlobDelete>(e =>
        {
            e.HasKey(p => p.Id);
            e.Property(p => p.Sha256).HasMaxLength(64).IsFixedLength().IsUnicode(false);
        });

        b.Entity<RefreshToken>(e =>
        {
            e.HasKey(t => t.Id);
            e.Property(t => t.TokenHash).HasMaxLength(64).IsFixedLength().IsUnicode(false);
            e.HasIndex(t => t.TokenHash).IsUnique();
            e.HasIndex(t => t.FamilyId);
            e.HasIndex(t => t.ExpiresAt);
            e.HasOne<AppUser>().WithMany().HasForeignKey(t => t.UserId).OnDelete(DeleteBehavior.Restrict);
        });
    }
}
