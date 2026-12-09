using System.Security.Cryptography;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using PitCrm.Application.Proposals;
using PitCrm.Domain.Organizations;
using PitCrm.Domain.Proposals;
using PitCrm.Infrastructure.Demands;
using PitCrm.Infrastructure.Identity;
using PitCrm.Infrastructure.Persistence;
using PitCrm.Infrastructure.Proposals;

namespace PitCrm.Api.Tests;

[Collection("PostgreSQL integration")]
public sealed class ProposalRetentionIntegrationTests
{
    [Fact]
    public async Task Retention_worker_archives_restores_and_discards_due_timelines()
    {
        await WithIsolatedDatabaseAsync(async (dbContext, services) =>
        {
            var (organizationId, actorId) = await CreateOrganizationAndUserAsync(dbContext, services);
            var now = DateTimeOffset.UtcNow;
            var closedAt = now.AddYears(-4);
            var request = CreateRequest(organizationId, actorId, "SOL-2026-0001", now);
            var discardedRequest = CreateRequest(organizationId, actorId, "SOL-2026-0002", now);
            dbContext.CommercialRequests.AddRange(request, discardedRequest);

            var timelineEventId = Guid.NewGuid();
            dbContext.ProposalTimelineEvents.Add(new ProposalTimelineEvent(timelineEventId, organizationId,
                request.Id, 1, ProposalHistoryEventTypes.ActivityRecorded, ProposalHistoryActorTypes.Human,
                actorId, null, now.AddYears(-3), activityType: "Ligação", text: "Histórico a arquivar"));
            dbContext.ProposalTimelineMentions.Add(new ProposalTimelineMention(Guid.NewGuid(),
                organizationId, timelineEventId, actorId));
            dbContext.ProposalEventSequences.Add(new ProposalEventSequence(organizationId, request.Id, 1));

            var dueCycle = new ProposalRetentionCycle(organizationId, request.Id, 1,
                closedAt, closedAt.AddYears(2), closedAtKnown: true);
            var discardCycle = new ProposalRetentionCycle(organizationId, discardedRequest.Id, 1,
                closedAt, closedAt.AddYears(2), closedAtKnown: true);
            discardCycle.Archive(now.AddMonths(-2), now.AddDays(-1));
            dbContext.ProposalRetentionCycles.AddRange(dueCycle, discardCycle);
            dbContext.ProposalTimelineArchives.Add(new ProposalTimelineArchive(organizationId,
                discardedRequest.Id, 1, "[]", now.AddMonths(-2), now.AddDays(-1)));
            await dbContext.SaveChangesAsync();

            await dbContext.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE "CommercialRequests" SET "Status" = {CommercialRequest.Approved}
                WHERE "OrganizationId" = {organizationId}
                    AND "Id" IN ({request.Id}, {discardedRequest.Id})
                """);
            dbContext.ChangeTracker.Clear();

            var aggregateProcessor = CreateAggregateProcessor(dbContext);
            var retentionProcessor = new ProposalRetentionProcessor(dbContext, aggregateProcessor);
            await retentionProcessor.ProcessDueAsync(CancellationToken.None);

            var archivedCycle = await dbContext.ProposalRetentionCycles.SingleAsync(value =>
                value.OrganizationId == organizationId && value.CommercialRequestId == request.Id);
            Assert.Equal("Archived", archivedCycle.State);
            Assert.Empty(await dbContext.ProposalTimelineEvents.Where(value =>
                value.OrganizationId == organizationId && value.CommercialRequestId == request.Id).ToListAsync());
            var archive = await dbContext.ProposalTimelineArchives.SingleAsync(value =>
                value.OrganizationId == organizationId && value.CommercialRequestId == request.Id);

            var historyStore = new PersistenceProposalHistoryStore(dbContext,
                new PersistenceProposalStore(dbContext, new PersistenceDemandDraftStore(dbContext)));
            var archivedPage = await historyStore.ReadArchiveAsync(organizationId, request.Id, actorId,
                1, 50, now, CancellationToken.None);
            Assert.NotNull(archivedPage);
            var archivedEvent = Assert.Single(archivedPage.Items, value => value.Id == timelineEventId);
            Assert.Equal("Histórico a arquivar", archivedEvent.Text);
            Assert.Equal([actorId], archivedEvent.MentionedUserIds);
            Assert.True(archive.DiscardAtUtc > DateTimeOffset.UtcNow);

            var discardState = await dbContext.ProposalRetentionCycles.AsNoTracking().SingleAsync(value =>
                value.OrganizationId == organizationId && value.CommercialRequestId == discardedRequest.Id);
            Assert.Equal("Discarded", discardState.State);
            Assert.False(await dbContext.ProposalTimelineArchives.AnyAsync(value =>
                value.OrganizationId == organizationId && value.CommercialRequestId == discardedRequest.Id));

            dbContext.ChangeTracker.Clear();
            var proposalStore = new PersistenceProposalStore(dbContext, new PersistenceDemandDraftStore(dbContext));
            var reopened = await proposalStore.CreateRevisionAsync(organizationId, request.Id, actorId,
                new CreateProposalRevisionInput(1, [new ProposalItemInput("Restauração de teste", 150m)], null, null),
                DateTimeOffset.UtcNow, CancellationToken.None);
            Assert.Equal(ProposalFailure.None, reopened.Failure);
            var restoredCycle = await dbContext.ProposalRetentionCycles.AsNoTracking().SingleAsync(value =>
                value.OrganizationId == organizationId && value.CommercialRequestId == request.Id);
            Assert.Equal("Restored", restoredCycle.State);
            Assert.False(await dbContext.ProposalTimelineArchives.AnyAsync(value =>
                value.OrganizationId == organizationId && value.CommercialRequestId == request.Id));
            var restoredEvent = await dbContext.ProposalTimelineEvents.AsNoTracking().SingleAsync(value =>
                value.OrganizationId == organizationId && value.CommercialRequestId == request.Id
                && value.Id == timelineEventId);
            Assert.Equal("Histórico a arquivar", restoredEvent.Text);
            Assert.True(await dbContext.ProposalTimelineMentions.AnyAsync(value =>
                value.OrganizationId == organizationId && value.EventId == timelineEventId
                && value.MentionedUserId == actorId));
        });
    }

    [Fact]
    public async Task Retention_worker_redacts_seals_suppresses_and_invalidates_late_audit_arrivals()
    {
        await WithIsolatedDatabaseAsync(async (dbContext, services) =>
        {
            var (organizationId, actorId) = await CreateOrganizationAndUserAsync(dbContext, services);
            var now = DateTimeOffset.UtcNow;
            var request = CreateRequest(organizationId, actorId, "SOL-2026-0001", now);
            dbContext.CommercialRequests.Add(request);
            var occurredAt = new DateTimeOffset(now.UtcDateTime.Year - 1, now.UtcDateTime.Month,
                1, 12, 0, 0, TimeSpan.Zero);
            var firstAuditId = Guid.NewGuid();
            dbContext.ProposalAuditEvents.Add(new ProposalAuditEvent(firstAuditId, organizationId,
                "StageChanged", ProposalAuditAggregateCategories.Transitions, ProposalHistoryActorTypes.Human,
                actorId, null, occurredAt, request.Id, detailsJson: "{\"private\":\"fixture-only\"}"));
            await dbContext.SaveChangesAsync();

            var aggregateProcessor = CreateAggregateProcessor(dbContext);
            var retentionProcessor = new ProposalRetentionProcessor(dbContext, aggregateProcessor);
            await retentionProcessor.ProcessDueAsync(CancellationToken.None);

            var redacted = await dbContext.ProposalAuditEvents.AsNoTracking().SingleAsync(value => value.Id == firstAuditId);
            Assert.Equal("Redacted", redacted.ActorType);
            Assert.Null(redacted.ActorUserId);
            Assert.Null(redacted.CommercialRequestId);
            Assert.Null(redacted.TimelineEventId);
            Assert.Null(redacted.DetailsJson);
            Assert.NotNull(redacted.RedactedAtUtc);
            Assert.True(await dbContext.ProposalAuditEvents.AsNoTracking().AnyAsync(value =>
                value.OrganizationId == organizationId && value.CommercialRequestId == request.Id
                && value.EventType == "AuditDetailsRedacted"));

            var monthStart = ProposalHistoryRetentionRules.LocalMonthStart(occurredAt);
            var month = await dbContext.ProposalAuditAggregateMonths.AsNoTracking().SingleAsync(value =>
                value.OrganizationId == organizationId && value.MonthStart == monthStart);
            Assert.Equal(ProposalAuditAggregateWindowStates.Open, month.State);
            var window = await dbContext.ProposalAuditAggregateWindows.AsNoTracking().SingleAsync(value =>
                value.OrganizationId == organizationId && value.MonthStart == monthStart
                && value.Category == ProposalAuditAggregateCategories.Transitions);
            Assert.Equal(ProposalAuditAggregateWindowStates.Open, window.State);

            await using (var transaction = await dbContext.Database.BeginTransactionAsync())
            {
                var maturity = ProposalHistoryRetentionRules.AuditAggregateMonthMaturesAtUtc(monthStart);
                await aggregateProcessor.SealReadyWindowsAsync(maturity.AddMinutes(1), CancellationToken.None);
                await transaction.CommitAsync();
            }
            dbContext.ChangeTracker.Clear();
            var sealedMonth = await dbContext.ProposalAuditAggregateMonths.AsNoTracking().SingleAsync(value =>
                value.OrganizationId == organizationId && value.MonthStart == monthStart);
            Assert.Equal(ProposalAuditAggregateWindowStates.Sealed, sealedMonth.State);
            var sealedWindow = await dbContext.ProposalAuditAggregateWindows.AsNoTracking().SingleAsync(value =>
                value.OrganizationId == organizationId && value.MonthStart == monthStart
                && value.Category == ProposalAuditAggregateCategories.Transitions);
            Assert.Equal(ProposalAuditAggregateWindowStates.Sealed, sealedWindow.State);
            Assert.Equal(1, sealedWindow.DistinctRequestCount);

            var suppressionMonthStart = new DateOnly(2023, 1, 1);
            var suppressionMonth = new ProposalAuditAggregateMonth(organizationId, suppressionMonthStart);
            suppressionMonth.Seal(now);
            var transitionWindow = CreateSealedWindow(organizationId, suppressionMonthStart,
                ProposalAuditAggregateCategories.Transitions, 40, now);
            var catalogWindow = CreateSealedWindow(organizationId, suppressionMonthStart,
                ProposalAuditAggregateCategories.Catalog, 9, now);
            var activityWindow = CreateSealedWindow(organizationId, suppressionMonthStart,
                ProposalAuditAggregateCategories.ActivityAndComments, 15, now);
            dbContext.ProposalAuditAggregateMonths.Add(suppressionMonth);
            dbContext.ProposalAuditAggregateWindows.AddRange(transitionWindow, catalogWindow, activityWindow);
            await dbContext.SaveChangesAsync();
            var aggregateStore = new PersistenceProposalAuditAggregateStore(dbContext);
            var published = await aggregateStore.GetPublishedMonthAsync(organizationId,
                suppressionMonthStart, CancellationToken.None);
            Assert.Collection(published.Cells, cell =>
            {
                Assert.Equal(ProposalAuditAggregateCategories.ActivityAndComments, cell.Category);
                Assert.Equal(15, cell.DistinctRequests);
            });

            dbContext.ChangeTracker.Clear();
            var lateAuditId = Guid.NewGuid();
            dbContext.ProposalAuditEvents.Add(new ProposalAuditEvent(lateAuditId, organizationId,
                "StageChanged", ProposalAuditAggregateCategories.Transitions, ProposalHistoryActorTypes.Human,
                actorId, null, occurredAt.AddDays(2), request.Id, detailsJson: "{\"late\":true}"));
            await dbContext.SaveChangesAsync();
            await retentionProcessor.ProcessDueAsync(CancellationToken.None);

            var invalidatedMonth = await dbContext.ProposalAuditAggregateMonths.AsNoTracking().SingleAsync(value =>
                value.OrganizationId == organizationId && value.MonthStart == monthStart);
            Assert.Equal(ProposalAuditAggregateWindowStates.Invalidated, invalidatedMonth.State);
            var invalidatedWindow = await dbContext.ProposalAuditAggregateWindows.AsNoTracking().SingleAsync(value =>
                value.OrganizationId == organizationId && value.MonthStart == monthStart
                && value.Category == ProposalAuditAggregateCategories.Transitions);
            Assert.Equal(ProposalAuditAggregateWindowStates.Invalidated, invalidatedWindow.State);
            var quarantine = await dbContext.ProposalAuditAggregateQuarantines.AsNoTracking().SingleAsync(value =>
                value.OrganizationId == organizationId && value.MonthStart == monthStart
                && value.Category == ProposalAuditAggregateCategories.Transitions);
            Assert.Equal(1, quarantine.EventCount);
            Assert.Equal("Redacted", (await dbContext.ProposalAuditEvents.AsNoTracking()
                .SingleAsync(value => value.Id == lateAuditId)).ActorType);
            var invalidatedPublication = await aggregateStore.GetPublishedMonthAsync(organizationId,
                monthStart, CancellationToken.None);
            Assert.Empty(invalidatedPublication.Cells);
        });
    }

    private static async Task WithIsolatedDatabaseAsync(Func<PitCrmDbContext, IServiceProvider, Task> action)
    {
        var baseConnectionString = Environment.GetEnvironmentVariable("PITCRM_TEST_CONNECTION");
        Assert.False(string.IsNullOrWhiteSpace(baseConnectionString),
            "Set PITCRM_TEST_CONNECTION to the authorized local PostgreSQL test database.");

        var schemaName = $"proposal_retention_{Guid.NewGuid():N}";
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
            await dbContext.Database.MigrateAsync();
            await action(dbContext, scope.ServiceProvider);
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

    private static async Task<(Guid OrganizationId, Guid UserId)> CreateOrganizationAndUserAsync(
        PitCrmDbContext dbContext, IServiceProvider services)
    {
        var organizationId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        dbContext.Organizations.Add(new Organization(organizationId, "Retenção AC-T05"));
        await dbContext.SaveChangesAsync();
        var email = $"retention-{userId:N}@example.invalid";
        var user = new ApplicationUser
        {
            Id = userId,
            UserName = email,
            Email = email,
            DisplayName = "Fixture de retenção",
            OrganizationId = organizationId,
            IsActive = true
        };
        var userManager = services.GetRequiredService<UserManager<ApplicationUser>>();
        Assert.True((await userManager.CreateAsync(user, $"Retention-{Guid.NewGuid():N}-Aa1!")).Succeeded);
        return (organizationId, userId);
    }

    private static CommercialRequest CreateRequest(Guid organizationId, Guid actorId, string number,
        DateTimeOffset now) => new(Guid.NewGuid(), organizationId, actorId, number, null,
        "Prospect de retenção", null, null, null, actorId, "E-mail", "Fixture para retenção", now);

    private static ProposalAuditAggregateWindow CreateSealedWindow(Guid organizationId, DateOnly monthStart,
        string category, long count, DateTimeOffset now)
    {
        var window = new ProposalAuditAggregateWindow(organizationId, monthStart, category);
        window.Seal(count, now);
        return window;
    }

    private static PersistenceProposalAuditAggregateProcessor CreateAggregateProcessor(PitCrmDbContext dbContext)
    {
        var ephemeralKey = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["AuditAggregation:HmacKey"] = ephemeralKey
        }).Build();
        return new PersistenceProposalAuditAggregateProcessor(dbContext, new AuditAggregateTokenFactory(configuration));
    }
}
