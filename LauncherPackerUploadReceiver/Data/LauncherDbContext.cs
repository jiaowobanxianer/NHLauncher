using Launcher.Shared;
using LauncherPakcerUploadReceiver.Controllers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Newtonsoft.Json;

namespace LauncherPakcerUploadReceiver.Data
{
    public class LauncherDbContext : DbContext
    {
        public DbSet<UserAccount> Users { get; set; } = null!;
        public DbSet<UserSession> UserSessions { get; set; } = null!;
        public DbSet<ProjectGrant> ProjectGrants { get; set; } = null!;
        public DbSet<ChannelActivity> ChannelActivities { get; set; } = null!;
        public DbSet<ManagementAudit> ManagementAudits { get; set; } = null!;
        public DbSet<Project> Projects { get; set; } = null!; // 新增项目表

        public LauncherDbContext(DbContextOptions<LauncherDbContext> options)
            : base(options) { }
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<ManagementAudit>(entity =>
            {
                entity.Property(a => a.Actor).HasMaxLength(64);
                entity.Property(a => a.Role).HasMaxLength(32);
                entity.Property(a => a.Operation).HasMaxLength(32);
                entity.Property(a => a.Target).HasMaxLength(1024);
                entity.Property(a => a.Subject).HasMaxLength(255);
                entity.Property(a => a.Detail).HasMaxLength(160);
            });
            modelBuilder.Entity<ChannelActivity>(entity =>
            {
                entity.HasKey(x => new { x.ProjectId, x.DayUtc, x.UserId });
                entity.HasOne<Project>().WithMany().HasForeignKey(x => x.ProjectId).OnDelete(DeleteBehavior.Cascade);
                entity.HasOne<UserAccount>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
            });
            modelBuilder.Entity<ProjectGrant>(entity =>
            {
                entity.HasKey(x => x.Id);
                entity.Property(x => x.CodeDigest).HasMaxLength(64);
                entity.HasIndex(x => x.CodeDigest).IsUnique();
                entity.HasIndex(x => new { x.UserId, x.ProjectId, x.RevokedUtc });
                entity.HasOne<Project>().WithMany().HasForeignKey(x => x.ProjectId).OnDelete(DeleteBehavior.Restrict);
                entity.HasOne<UserAccount>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Restrict);
            });
            // ---------------- UserAccount ----------------
            modelBuilder.Entity<UserAccount>(entity =>
            {
                entity.HasKey(u => u.Id);
                entity.Property(u => u.Id).ValueGeneratedOnAdd(); // 确保这行紧跟主键定义

                entity.Property(e => e.UserName)
                    .HasColumnType("varchar(255)")
                    .HasMaxLength(255)
                    .IsRequired();

                entity.HasIndex(e => e.UserName).IsUnique();

                // 统一配置 AccessibleProjectIds
                var comparer = new Microsoft.EntityFrameworkCore.ChangeTracking.ValueComparer<ICollection<int>>(
                    (c1, c2) => (c1 == null && c2 == null) || (c1 != null && c2 != null && c1.SequenceEqual(c2)),
                    c => c.Aggregate(0, (a, v) => HashCode.Combine(a, v.GetHashCode())),
                    c => c.ToList());

                entity.Property(e => e.AccessibleProjectIds)
                    .HasConversion(
                        v => JsonConvert.SerializeObject(v),
                        v => JsonConvert.DeserializeObject<List<int>>(v) ?? new List<int>()
                    )
                    .Metadata.SetValueComparer(comparer);
            });

            // ---------------- UserSession ----------------
            modelBuilder.Entity<UserSession>(entity =>
            {
                entity.HasKey(e => e.Id);
                entity.Property(e => e.Id)
          .ValueGeneratedOnAdd(); // 关键：自增
                entity.HasOne(s => s.User)
                      .WithMany(u => u.Sessions)
                      .HasForeignKey(s => s.UserId)
                      .OnDelete(DeleteBehavior.Cascade);
            });

            // ---------------- Project ----------------
            modelBuilder.Entity<Project>(entity =>
            {
                entity.Ignore(p => p.Listing);
                entity.HasKey(p => p.Id); // 明确主键

                entity.Property(p => p.Id)
                      .ValueGeneratedOnAdd();

                entity.Property(p => p.ProjectName)
                      .HasColumnType("varchar(255)")
                      .IsUnicode(false)
                      .HasMaxLength(255)
                      .IsRequired();

                entity.Property(p => p.TargetPath)
                      .HasColumnType("varchar(500)")
                      .IsUnicode(false)
                      .IsRequired();
            });


            base.OnModelCreating(modelBuilder);
        }
    }
}
