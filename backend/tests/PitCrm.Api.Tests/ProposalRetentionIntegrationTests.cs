using System.Security.Cryptography;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using PitCrm.Application.Proposals;
using PitCrm.Domain.Customers;
using PitCrm.Domain.Demands;
using PitCrm.Domain.Locations;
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
    public async Task Record_events_reject_terminal_archived_and_discarded_requests_but_allow_reopened_requests()
    {
        await WithIsolatedDatabaseAsync(async (dbContext, services) =>
        {
            var (organizationId, actorId) = await CreateOrganizationAndUserAsync(dbContext, services);
            var now = DateTimeOffset.UtcNow;
            var archivedRequest = CreateRequest(organizationId, actorId, "SOL-2026-0001", now);
            var discardedRequest = CreateRequest(organizationId, actorId, "SOL-2026-0002", now);
            dbContext.CommercialRequests.AddRange(archivedRequest, discardedRequest);

            var archivedCycle = new ProposalRetentionCycle(organizationId, archivedRequest.Id, 1,
                now.AddYears(-3), now.AddYears(-1), closedAtKnown: true);
            archivedCycle.Archive(now.AddDays(-10), now.AddDays(20));
            var discardedCycle = new ProposalRetentionCycle(organizationId, discardedRequest.Id, 1,
                now.AddYears(-3), now.AddYears(-1), closedAtKnown: true);
            discardedCycle.Archive(now.AddDays(-40), now.AddDays(-10));
            discardedCycle.Discard();
            dbContext.ProposalRetentionCycles.AddRange(archivedCycle, discardedCycle);
            dbContext.ProposalTimelineArchives.Add(new ProposalTimelineArchive(organizationId,
                archivedRequest.Id, 1, "[]", now.AddDays(-10), now.AddDays(20)));
            await dbContext.SaveChangesAsync();
            await dbContext.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE "CommercialRequests" SET "Status" = {CommercialRequest.Approved}
                WHERE "OrganizationId" = {organizationId}
                    AND "Id" IN ({archivedRequest.Id}, {discardedRequest.Id})
                """);
            dbContext.ChangeTracker.Clear();

            var historyStore = new PersistenceProposalHistoryStore(dbContext,
                new PersistenceProposalStore(dbContext, new PersistenceDemandDraftStore(dbContext)));
            foreach (var requestId in new[] { archivedRequest.Id, discardedRequest.Id })
            {
                var activity = await historyStore.RecordActivityAsync(organizationId, requestId, actorId,
                    Guid.CreateVersion7(), new ProposalActivityInput("Ligação", "Atividade bloqueada", []),
                    now, CancellationToken.None);
                Assert.Equal(ProposalFailure.InvalidState, activity.Failure);
                var comment = await historyStore.RecordCommentAsync(organizationId, requestId, actorId,
                    Guid.CreateVersion7(), new ProposalActivityInput(null, "Comentário bloqueado", []),
                    now, CancellationToken.None);
                Assert.Equal(ProposalFailure.InvalidState, comment.Failure);
            }

            foreach (var requestId in new[] { archivedRequest.Id, discardedRequest.Id })
            {
                dbContext.ChangeTracker.Clear();
                var reopened = await new PersistenceProposalStore(dbContext,
                        new PersistenceDemandDraftStore(dbContext))
                    .CreateRevisionAsync(organizationId, requestId, actorId,
                        new CreateProposalRevisionInput(1, [new ProposalItemInput("Nova revisão", 250m)], null, null),
                        now, CancellationToken.None);
                Assert.Equal(ProposalFailure.None, reopened.Failure);
                dbContext.ChangeTracker.Clear();

                var activity = await new PersistenceProposalHistoryStore(dbContext,
                        new PersistenceProposalStore(dbContext, new PersistenceDemandDraftStore(dbContext)))
                    .RecordActivityAsync(organizationId, requestId, actorId, Guid.CreateVersion7(),
                        new ProposalActivityInput("Ligação", "Atividade após reabertura", []),
                        now, CancellationToken.None);
                Assert.Equal(ProposalFailure.None, activity.Failure);
                var comment = await new PersistenceProposalHistoryStore(dbContext,
                        new PersistenceProposalStore(dbContext, new PersistenceDemandDraftStore(dbContext)))
                    .RecordCommentAsync(organizationId, requestId, actorId, Guid.CreateVersion7(),
                        new ProposalActivityInput(null, "Comentário após reabertura", []),
                        now, CancellationToken.None);
                Assert.Equal(ProposalFailure.None, comment.Failure);
            }

            Assert.Equal(4, await dbContext.ProposalTimelineEvents.CountAsync(value =>
                value.OrganizationId == organizationId
                && (value.EventType == ProposalHistoryEventTypes.ActivityRecorded
                    || value.EventType == ProposalHistoryEventTypes.CommentAdded)));
        });
    }

    [Fact]
    public async Task Timeline_reads_use_postgres_clock_before_at_and_after_archive_cutoff()
    {
        await WithIsolatedDatabaseAsync(async (dbContext, services) =>
        {
            var (organizationId, actorId) = await CreateOrganizationAndUserAsync(dbContext, services);
            var now = await dbContext.Database.SqlQuery<DateTimeOffset>($"SELECT clock_timestamp() AS \"Value\"")
                .SingleAsync();
            var customerId = Guid.NewGuid();
            var locationId = Guid.NewGuid();
            dbContext.Customers.Add(new Customer(customerId, organizationId, actorId, "Cliente sintético",
                null, null, null, null, null, null, null, now));
            dbContext.CustomerLocations.Add(new CustomerLocation(locationId, organizationId, customerId,
                actorId, "Local sintético", "Rua de teste, 1", null, null, null, null, now));

            var cutoffs = new[] { now.AddMinutes(1), now, now.AddMinutes(-1) };
            var requests = new List<CommercialRequest>();
            var demands = new List<Demand>();
            for (var index = 0; index < cutoffs.Length; index++)
            {
                var requestId = Guid.NewGuid();
                var request = new CommercialRequest(requestId, organizationId, actorId,
                    $"SOL-2026-{index + 1:0000}", null, "Proposta sintética", null, null, null,
                    actorId, "E-mail", "Proposta para teste de cutoff", now);
                var revision = new ProposalRevision(Guid.NewGuid(), organizationId, requestId, 1, actorId,
                    [("Item sintético", 100m)], null, null, now);
                var demand = new Demand(Guid.NewGuid(), organizationId, customerId, locationId, actorId, actorId,
                    "Demanda sintética para timeline", "E-mail", null, null, now, revision.Id);
                demand.AssignReferenceNumber(index + 1);
                requests.Add(request);
                demands.Add(demand);
                dbContext.CommercialRequests.Add(request);
                dbContext.ProposalRevisions.Add(revision);
                dbContext.Demands.Add(demand);
                dbContext.ProposalTimelineEvents.Add(new ProposalTimelineEvent(Guid.NewGuid(), organizationId,
                    request.Id, 1, ProposalHistoryEventTypes.ActivityRecorded, ProposalHistoryActorTypes.Human,
                    actorId, null, now.AddSeconds(-1), activityType: "Ligação", text: "Evento sintético"));
                dbContext.ProposalRetentionCycles.Add(new ProposalRetentionCycle(organizationId, request.Id, 1,
                    now.AddYears(-3), cutoffs[index], closedAtKnown: true));
            }
            await dbContext.SaveChangesAsync();
            await dbContext.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE "CommercialRequests" SET "Status" = {CommercialRequest.Approved}
                WHERE "OrganizationId" = {organizationId}
                """);
            dbContext.ChangeTracker.Clear();

            var historyStore = new PersistenceProposalHistoryStore(dbContext,
                new PersistenceProposalStore(dbContext, new PersistenceDemandDraftStore(dbContext)));
            var expectedCounts = new[] { 1, 0, 0 };
            for (var index = 0; index < cutoffs.Length; index++)
            {
                var timeline = await historyStore.GetTimelineAsync(organizationId, requests[index].Id,
                    1, 20, CancellationToken.None);
                Assert.NotNull(timeline);
                Assert.Equal(expectedCounts[index], timeline.TotalCount);
                var operatorTimeline = await historyStore.GetOperatorTimelineAsync(organizationId, demands[index].Id,
                    1, 20, CancellationToken.None);
                Assert.NotNull(operatorTimeline);
                Assert.Equal(expectedCounts[index], operatorTimeline.TotalCount);
            }
        });
    }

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
