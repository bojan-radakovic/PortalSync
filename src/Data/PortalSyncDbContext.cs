using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace Data;

public sealed class PortalSyncDbContext(DbContextOptions<PortalSyncDbContext> options) : DbContext(options)
{
    public DbSet<Run> Runs => Set<Run>();
    public DbSet<Job> Jobs => Set<Job>();
    public DbSet<PortalState> PortalStates => Set<PortalState>();

    protected override void ConfigureConventions(ModelConfigurationBuilder configuration)
    {
        configuration.Properties<OrderStatus>().HaveConversion<string>().HaveMaxLength(20);
        configuration.Properties<JobStatus>().HaveConversion<string>().HaveMaxLength(20);
        configuration.Properties<ErrorType>().HaveConversion<string>().HaveMaxLength(20);
    }

    protected override void OnModelCreating(ModelBuilder model)
    {
        model.Entity<Job>(job =>
        {
            job.Property(j => j.OrderNumber).HasMaxLength(50);
            job.Property(j => j.TimelineId).HasMaxLength(32);
            job.Property(j => j.Version).IsRowVersion(); // maps to xmin
            job.HasIndex(j => new { j.RunId, j.OrderNumber }).IsUnique();
        });

        model.Entity<PortalState>(state =>
        {
            state.Property(s => s.Id).ValueGeneratedNever();
            state.HasData(new PortalState());
        });
    }
}

/// <summary>Used only by dotnet-ef to create migrations. It never connects.</summary>
internal sealed class DesignTimeFactory : IDesignTimeDbContextFactory<PortalSyncDbContext>
{
    public PortalSyncDbContext CreateDbContext(string[] args) =>
        new(new DbContextOptionsBuilder<PortalSyncDbContext>().UseNpgsql("Host=design-time").Options);
}
