using PitCrm.Api.Features.Proposals;

namespace PitCrm.Api.Tests;

public sealed class ProposalSortDirectionTests
{
    [Theory]
    [InlineData("asc", true)]
    [InlineData("ASC", true)]
    [InlineData("desc", false)]
    [InlineData("DESC", false)]
    [InlineData(null, false)]
    public void IsSortAscending_maps_direction_and_preserves_descending_default(
        string? direction, bool expected)
    {
        Assert.Equal(expected, ProposalEndpoints.IsSortAscending(direction));
    }
}
