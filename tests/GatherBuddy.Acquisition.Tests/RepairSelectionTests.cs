using GatherBuddy.Crafting;
using Xunit;

namespace GatherBuddy.Acquisition.Tests;

// One repair order for Vulcan crafting and Auto Gather: preferred method first, the other as fallback.
public class RepairSelectionTests
{
    [Theory]
    [InlineData(true, true, true, RepairMethod.Npc)]
    [InlineData(true, true, false, RepairMethod.Self)]
    [InlineData(true, false, true, RepairMethod.Npc)]
    [InlineData(true, false, false, RepairMethod.None)]
    [InlineData(false, true, true, RepairMethod.Self)]
    [InlineData(false, true, false, RepairMethod.Self)]
    [InlineData(false, false, true, RepairMethod.Npc)]
    [InlineData(false, false, false, RepairMethod.None)]
    public void ChoosesPreferredMethodThenFallsBack(bool npcFirst, bool self, bool npc, RepairMethod expected)
        => Assert.Equal(expected, RepairSelection.Choose(npcFirst, self, npc));

    [Fact]
    public void NoneReasonNamesTheNpcProblem()
        => Assert.Contains("not enough gil", RepairSelection.NoneReason(false, true, "not enough gil (5/900)"));
}
