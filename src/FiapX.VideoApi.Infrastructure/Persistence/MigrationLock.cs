using Microsoft.EntityFrameworkCore;

namespace FiapX.VideoApi.Infrastructure.Persistence;

/// <summary>
/// Applies the migrations with one PostgreSQL session-level advisory lock around the whole run, so replicas that start
/// together (Database:MigrateOnStartup) apply each migration exactly once.
/// </summary>
/// <remarks>
/// The built-in lock is not enough. Npgsql locks <c>__EFMigrationsHistory</c> inside the migration transaction
/// (<c>LockReleaseBehavior.Transaction</c>), and EF Core 10 commits after every migration. The lock is therefore released
/// between migrations, while the list of pending migrations was read only once: with two pending migrations, another
/// replica can apply the second one in that gap, and this one then fails applying it again ("column already exists").
/// A session lock on the connection EF Core uses survives those commits.
/// </remarks>
public static class MigrationLock
{
    /// <summary>Arbitrary, fixed key; only needs to be unique among the advisory locks used on this database.</summary>
    public const long Key = 0x6669_6170_7876_6D67; // "fiapxvmg"

    public static async Task MigrateWithLockAsync(this VideoDbContext db, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(db);

        // Opened here, EF Core keeps using (and never closes) this connection during the migration.
        await db.Database.OpenConnectionAsync(cancellationToken);
        try
        {
            await db.Database.ExecuteSqlAsync($"SELECT pg_advisory_lock({Key})", cancellationToken);
            try
            {
                await db.Database.MigrateAsync(cancellationToken);
            }
            finally
            {
                await db.Database.ExecuteSqlAsync($"SELECT pg_advisory_unlock({Key})", CancellationToken.None);
            }
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
    }
}
