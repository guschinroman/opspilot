using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using OpsPilot.Api.Domain;

namespace OpsPilot.Api.Data;

public class OpsPilotDbContext(DbContextOptions<OpsPilotDbContext> options) : DbContext(options)
{
    public DbSet<IncidentRun> Runs => Set<IncidentRun>();
    public DbSet<RunStep> Steps => Set<RunStep>();
    public DbSet<ActionApproval> Approvals => Set<ActionApproval>();
    public DbSet<OutboxMessage> Outbox => Set<OutboxMessage>();

    // SQLite has no time zone type: store UTC and read it back as DateTimeKind.Utc.
    protected override void ConfigureConventions(ModelConfigurationBuilder c)
    {
        c.Properties<DateTime>().HaveConversion<UtcConverter>();
        c.Properties<DateTime?>().HaveConversion<UtcConverter>();
    }

    private sealed class UtcConverter() : ValueConverter<DateTime, DateTime>(
        v => v.ToUniversalTime(), v => DateTime.SpecifyKind(v, DateTimeKind.Utc));

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<IncidentRun>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.Title).HasMaxLength(200);
            e.Property(x => x.Status).HasConversion<string>().HasMaxLength(32);
            e.HasIndex(x => x.Status);
            e.HasIndex(x => x.CreatedAt);
            e.HasMany(x => x.Steps).WithOne().HasForeignKey(s => s.RunId).OnDelete(DeleteBehavior.Cascade);
            e.HasMany(x => x.Approvals).WithOne().HasForeignKey(a => a.RunId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<RunStep>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.Agent).HasMaxLength(32);
            e.HasIndex(x => new { x.RunId, x.Sequence });
        });
        b.Entity<ActionApproval>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.Decision).HasConversion<string>().HasMaxLength(16);
            e.HasIndex(x => new { x.RunId, x.ActionOrder }).IsUnique();
        });
        b.Entity<OutboxMessage>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.Type).HasMaxLength(64);
            e.HasIndex(x => x.PublishedAt);
        });
    }
}
