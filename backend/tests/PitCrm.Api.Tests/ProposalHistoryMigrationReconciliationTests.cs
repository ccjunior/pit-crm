using System.Reflection;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Npgsql;
using PitCrm.Domain.Organizations;
using PitCrm.Domain.Proposals;
using PitCrm.Infrastructure.Identity;
using PitCrm.Infrastructure.Persistence;
using PitCrm.Infrastructure.Persistence.Migrations;

namespace PitCrm.Api.Tests;

[Collection("PostgreSQL integration")]
public sealed class ProposalHistoryMigrationReconciliationTests
{
    [Fact]
    public async Task AddProposalHistory_migrates_legacy_activities_and_reconciles_per_request_in_postgres()
    {
        var baseConnectionString = Environment.GetEnvironmentVariable("PITCRM_TEST_CONNECTION");
        Assert.False(string.IsNullOrWhiteSpace(baseConnectionString),
            "Set PITCRM_TEST_CONNECTION to a disposable PostgreSQL test database before running integration tests.");

        var schemaName = $"proposal_history_migration_{Guid.NewGuid():N}";
        var rootConnection = new NpgsqlConnectionStringBuilder(baseConnectionString) { SearchPath = "public" };
        var scopedConnection = new NpgsqlConnectionStringBuilder(baseConnectionString) { SearchPath = schemaName };
        await using (var connection = new NpgsqlConnection(rootConnection.ConnectionString))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = $"CREATE SCHEMA \"{schemaName}\"";
            await command.ExecuteNonQueryAsync();
        }

        try
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddDbContext<PitCrmDbContext>(options => options.UseNpgsql(scopedConnection.ConnectionString));
            services.AddIdentityCore<ApplicationUser>(options => options.User.RequireUniqueEmail = true)
                .AddRoles<IdentityRole<Guid>>()
                .AddEntityFrameworkStores<PitCrmDbContext>();

            using var provider = services.BuildServiceProvider();
            using var scope = provider.CreateScope();
            var dbContext = scope.ServiceProvider.GetRequiredService<PitCrmDbContext>();
            await dbContext.Database.MigrateAsync("20261125160000_AddProposalTrackingFields");

            var organizationId = Guid.NewGuid();
            var actorId = Guid.NewGuid();
            var requestId = Guid.NewGuid();
            var activityIds = new[]
            {
                Guid.Parse("00000000-0000-0000-0000-000000000001"),
                Guid.Parse("00000000-0000-0000-0000-000000000002"),
                Guid.Parse("00000000-0000-0000-0000-000000000003")
            };
            var occurredAt = DateTimeOffset.Parse("2026-11-25T12:00:00Z");
            dbContext.Organizations.Add(new Organization(organizationId, "Migração de histórico"));
            await dbContext.SaveChangesAsync();

            var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var email = $"migration-{actorId:N}@example.invalid";
            var user = new ApplicationUser
            {
                Id = actorId,
                UserName = email,
                Email = email,
                DisplayName = "Ator de fixture",
                OrganizationId = organizationId,
                IsActive = true
            };
            Assert.True((await userManager.CreateAsync(user, $"Migration-{Guid.NewGuid():N}-Aa1!")).Succeeded);

            dbContext.CommercialRequests.Add(new CommercialRequest(requestId, organizationId, actorId,
                "SOL-2026-0001", null, "Prospect legado", null, null, null, null, "E-mail",
                "Registro legado para a migração", occurredAt));
            dbContext.CommercialActivities.AddRange(
                new CommercialActivity(activityIds[0], organizationId, requestId, actorId,
                    "Call", "Primeira atividade legada", occurredAt.AddMinutes(1)),
                new CommercialActivity(activityIds[1], organizationId, requestId, actorId,
                    "Email", "Segunda atividade legada", occurredAt.AddMinutes(1)),
                new CommercialActivity(activityIds[2], organizationId, requestId, actorId,
                    "Visit", "Terceira atividade legada", occurredAt.AddMinutes(2)));
            await dbContext.SaveChangesAsync();

            await dbContext.Database.ExecuteSqlRawAsync("""
                ALTER TABLE "CommercialActivities"
                DROP CONSTRAINT "FK_CommercialActivities_AspNetUsers_OrganizationId_ActorUserId"
                """);
            var orphanId = Guid.NewGuid();
            var missingActorId = Guid.NewGuid();
            dbContext.CommercialActivities.Add(new CommercialActivity(orphanId, organizationId,
                requestId, missingActorId, "Call", "Atividade sem ator válido", occurredAt.AddMinutes(3)));
            await dbContext.SaveChangesAsync();

            await dbContext.Database.MigrateAsync();

            var events = await dbContext.ProposalTimelineEvents.AsNoTracking()
                .Where(value => value.OrganizationId == organizationId && value.CommercialRequestId == requestId)
                .OrderBy(value => value.Sequence)
                .ToListAsync();
            Assert.Equal(activityIds, events.Select(value => value.SourceLegacyId!.Value).ToArray());
            Assert.Equal(new long[] { 1, 2, 3 }, events.Select(value => value.Sequence).ToArray());
            Assert.All(events, value => Assert.Equal("LegacyActivity", value.EventType));

            var reconciliation = await dbContext.ProposalHistoryMigrationReconciliations.AsNoTracking()
                .SingleAsync(value => value.OrganizationId == organizationId);
            Assert.Equal(4, reconciliation.SourceCount);
            Assert.Equal(3, reconciliation.MigratedCount);
            Assert.Equal(1, reconciliation.QuarantinedCount);
            var quarantined = await dbContext.ProposalLegacyQuarantine.AsNoTracking()
                .SingleAsync(value => value.OrganizationId == organizationId);
            Assert.Equal(orphanId, quarantined.SourceId);
            Assert.Equal(requestId, quarantined.CommercialRequestId);
            Assert.Equal(missingActorId, quarantined.ActorUserId);
            Assert.Equal("Atividade sem ator válido", quarantined.Description);
        }
        finally
        {
            await using var connection = new NpgsqlConnection(rootConnection.ConnectionString);
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = $"DROP SCHEMA IF EXISTS \"{schemaName}\" CASCADE";
            await command.ExecuteNonQueryAsync();
            command.CommandText = "SELECT count(*) FROM pg_namespace WHERE nspname = @schemaName";
            command.Parameters.AddWithValue("schemaName", schemaName);
            Assert.Equal(0L, (long)(await command.ExecuteScalarAsync())!);
        }
    }

    [Fact]
    public async Task AddProposalHistory_rolls_back_partial_schema_changes_when_postgres_rejects_ddl()
    {
        var baseConnectionString = Environment.GetEnvironmentVariable("PITCRM_TEST_CONNECTION");
        Assert.False(string.IsNullOrWhiteSpace(baseConnectionString),
            "Set PITCRM_TEST_CONNECTION to the authorized local PostgreSQL test database.");

        var schemaName = $"proposal_history_rollback_{Guid.NewGuid():N}";
        var rootConnection = new NpgsqlConnectionStringBuilder(baseConnectionString) { SearchPath = "public" };
        var scopedConnection = new NpgsqlConnectionStringBuilder(baseConnectionString) { SearchPath = schemaName };
        await using (var connection = new NpgsqlConnection(rootConnection.ConnectionString))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = $"CREATE SCHEMA \"{schemaName}\"";
            await command.ExecuteNonQueryAsync();
        }

        try
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddDbContext<PitCrmDbContext>(options => options.UseNpgsql(scopedConnection.ConnectionString));
            using var provider = services.BuildServiceProvider();
            using var scope = provider.CreateScope();
            var dbContext = scope.ServiceProvider.GetRequiredService<PitCrmDbContext>();
            await dbContext.Database.MigrateAsync("20261125160000_AddProposalTrackingFields");
            await dbContext.Database.ExecuteSqlRawAsync("""
                CREATE TABLE "ProposalTimelineEvents" ("ConflictId" integer NOT NULL)
                """);

            var migrationFailure = await Record.ExceptionAsync(() => dbContext.Database.MigrateAsync());
            Assert.NotNull(migrationFailure);
            var appliedMigrations = await dbContext.Database.GetAppliedMigrationsAsync();
            Assert.DoesNotContain("20261125202555_AddProposalHistory", appliedMigrations);

            var earlierDdlWasRolledBack = await dbContext.Database.SqlQuery<bool>(
                $@"SELECT to_regclass('""ProposalAuditEvents""') IS NULL AS ""Value""").SingleAsync();
            Assert.True(earlierDdlWasRolledBack);
            var preexistingConflictRemains = await dbContext.Database.SqlQuery<bool>(
                $@"SELECT to_regclass('""ProposalTimelineEvents""') IS NOT NULL AS ""Value""").SingleAsync();
            Assert.True(preexistingConflictRemains);
        }
        finally
        {
            await using var connection = new NpgsqlConnection(rootConnection.ConnectionString);
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = $"DROP SCHEMA IF EXISTS \"{schemaName}\" CASCADE";
            await command.ExecuteNonQueryAsync();
            command.CommandText = "SELECT count(*) FROM pg_namespace WHERE nspname = @schemaName";
            command.Parameters.AddWithValue("schemaName", schemaName);
            Assert.Equal(0L, (long)(await command.ExecuteScalarAsync())!);
        }
    }

    [Fact]
    public void AddProposalHistory_reconciles_legacy_ids_links_and_payloads_per_organization_and_request()
    {
        var migration = new AddProposalHistory();
        var up = typeof(AddProposalHistory).GetMethod("Up", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(up);

        var migrationBuilder = new MigrationBuilder("Npgsql.EntityFrameworkCore.PostgreSQL");
        up.Invoke(migration, [migrationBuilder]);
        var sql = Assert.Single(migrationBuilder.Operations.OfType<SqlOperation>()).Sql;

        Assert.Contains("EXCEPT", sql);
        Assert.Contains("FULL JOIN destination_counts", sql);
        Assert.Contains("GROUP BY activity.\"OrganizationId\", activity.\"CommercialRequestId\"", sql);
        Assert.Contains("PARTITION BY valid.\"OrganizationId\", valid.\"CommercialRequestId\"", sql);
        Assert.Contains("PARTITION BY activity.\"OrganizationId\", activity.\"CommercialRequestId\"", sql);
        Assert.Contains("event.\"Sequence\" IS DISTINCT FROM expected.expected_sequence", sql);
        Assert.Contains("event.\"Id\" IS DISTINCT FROM activity.\"Id\"", sql);
        Assert.Contains("event.\"OrganizationId\" IS DISTINCT FROM activity.\"OrganizationId\"", sql);
        Assert.Contains("event.\"CommercialRequestId\" IS DISTINCT FROM activity.\"CommercialRequestId\"", sql);
        Assert.Contains("event.\"ActorUserId\" IS DISTINCT FROM activity.\"ActorUserId\"", sql);
        Assert.Contains("event.\"OccurredAtUtc\" IS DISTINCT FROM activity.\"OccurredAtUtc\"", sql);
        Assert.Contains("event.\"ActivityType\" IS DISTINCT FROM activity.\"EventType\"", sql);
        Assert.Contains("event.\"Text\" IS DISTINCT FROM activity.\"Description\"", sql);
        Assert.Contains("item.\"SourceId\" = activity.\"Id\"", sql);
        Assert.Contains("item.\"CommercialRequestId\" IS DISTINCT FROM activity.\"CommercialRequestId\"", sql);
        Assert.Contains("FROM \"CommercialRequests\" request", sql);
        Assert.Contains("FROM \"AspNetUsers\" actor", sql);
        Assert.Contains("FROM \"Organizations\" organization", sql);
        Assert.Contains("Proposal history migration contains orphan destination links.", sql);
    }
}
