using System.Reflection;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using PitCrm.Infrastructure.Persistence.Migrations;

namespace PitCrm.Api.Tests;

public sealed class ProposalHistoryMigrationReconciliationTests
{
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
