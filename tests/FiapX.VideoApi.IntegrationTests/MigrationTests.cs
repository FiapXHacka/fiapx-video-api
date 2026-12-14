using FiapX.VideoApi.Infrastructure.Persistence;
using FiapX.VideoApi.IntegrationTests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Testcontainers.PostgreSql;

namespace FiapX.VideoApi.IntegrationTests;

/// <summary>
/// Database:MigrateOnStartup with several replicas starting together applies every migration exactly once.
/// With two or more migrations, a plain MigrateAsync fails here ("column already exists"): see MigrationLock.
/// </summary>
public sealed class MigrationTests : IAsyncLifetime
{
    private readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder(TestImages.Postgres).WithDatabase("video_db").Build();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => await _postgres.StartAsync(Ct);

    public ValueTask DisposeAsync() => _postgres.DisposeAsync();

    [Fact]
    public async Task Concurrent_migrations_on_a_fresh_database_apply_once()
    {
        await Task.WhenAll(Enumerable.Range(0, 4).Select(async _ =>
        {
            await using var db = CreateDb();
            await db.MigrateWithLockAsync(Ct);
        }));

        await using var check = CreateDb();
        (await check.Database.GetAppliedMigrationsAsync(Ct)).Count().ShouldBe(check.Database.GetMigrations().Count());
        (await check.Database.GetPendingMigrationsAsync(Ct)).ShouldBeEmpty();
    }

    private VideoDbContext CreateDb() => new(new DbContextOptionsBuilder<VideoDbContext>()
        .UseNpgsql(_postgres.GetConnectionString())
        .UseSnakeCaseNamingConvention()
        .Options, TimeProvider.System);
}
