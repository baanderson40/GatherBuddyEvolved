using GatherBuddy.AutoGather;
using System.Numerics;
using Xunit;

namespace GatherBuddy.Acquisition.Tests;

public class GatherNodeLandingCandidateTests
{
    private static readonly Vector3 Node   = new(45.2793f, 30.29129f, 121.1708f);
    private static readonly Vector3 Player = new(-29.131857f, 47f, -50.998016f);

    [Fact]
    public void PreferredEndpointStaysFirstAndCandidatesAreCapped()
    {
        var preferred = new Vector3(44.82f, 31.09f, 121.375f);
        Vector3?[] projections =
        [
            Node + new Vector3(2, 0, 0), Node + new Vector3(-2, 0, 0), Node + new Vector3(0, 0, 2), Node + new Vector3(0, 0, -2),
        ];
        var candidates = GatherNodeApproachRules.SelectLandingCandidates(Node, preferred, projections, Player);
        Assert.Equal(GatherNodeApproachRules.MaxLandingCandidates, candidates.Length);
        Assert.Equal(preferred, candidates[0]);
        Assert.All(candidates, c => Assert.True(GatherNodeApproachRules.IsWithinInteractionRange(Node, c)));
    }

    [Fact]
    public void OutOfRangeAndDuplicateProjectionsAreDropped()
    {
        var preferred = Node + new Vector3(0.5f, 0, 0);
        Vector3?[] projections =
        [
            null,
            Node + new Vector3(0.7f, 0, 0),    // within 1 y of the preferred point
            Node + new Vector3(0, 5, 0),       // wrong floor
            Node + new Vector3(6, 0, 0),       // too far horizontally
            Node + new Vector3(-2, 0, 0),
        ];
        var candidates = GatherNodeApproachRules.SelectLandingCandidates(Node, preferred, projections, Player);
        Assert.Equal([preferred, Node + new Vector3(-2, 0, 0)], candidates);
    }

    [Fact]
    public void ExtraCandidatesPreferThePlayerSide()
    {
        var near = Node + new Vector3(-1.4f, 0, -1.4f); // toward the player (negative X and Z)
        var far  = Node + new Vector3(1.4f, 0, 1.4f);
        var candidates = GatherNodeApproachRules.SelectLandingCandidates(Node, Node, [far, near], Player);
        Assert.Equal(near, candidates[1]);
    }
}
