using GatherBuddy.AutoGather.Lists;
using Xunit;

namespace GatherBuddy.Compatibility.Tests;

public class AutoGatherListLoadingTests
{
    [Fact]
    public void SavedListWithNullFieldsStillLoads()
    {
        // A default struct has every reference field null, like a saved list with explicit nulls.
        var config = default(AutoGatherList.Config);

        // The return value reports whether the list needs re-saving, not whether it loaded.
        AutoGatherList.FromConfig(config, out var list);
        Assert.NotNull(list);
        Assert.Equal(string.Empty, list.Name);
        Assert.Empty(list.Items);
    }
}
