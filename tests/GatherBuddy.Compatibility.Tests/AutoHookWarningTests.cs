using GatherBuddy.AutoHookIntegration.Models;
using Newtonsoft.Json;
using Xunit;

namespace GatherBuddy.Compatibility.Tests;

public sealed class AutoHookWarningTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void IntuitionSwapWithoutBaitDoesNotForceBait(bool onGain)
    {
        var preset = new AHCustomPresetConfig("test");
        preset.SetIntuitionSwap(onGain, "next");
        var extra = Assert.IsType<AHExtraCfg>(preset.ExtraCfg);
        Assert.True(extra.Enabled);
        Assert.False(extra.ForceBaitSwap);
        Assert.Equal(0u, extra.ForcedBaitId);
        var trigger = Assert.Single(extra.Triggers);
        Assert.True(trigger.Enabled);
        Assert.True(trigger.SwapPreset);
        Assert.Equal("next", trigger.PresetToSwap);
        Assert.False(trigger.SwapBait);
        Assert.True(trigger.ResetFishCaughtCounter);
        var condition = Assert.Single(Assert.Single(trigger.ConditionSet!.Groups).Conditions);
        Assert.Equal("IntuitionActiveCD", condition.Type);
        Assert.Equal(!onGain, condition.Parameters.ContainsKey("inv"));
        Assert.Contains("next", JsonConvert.SerializeObject(preset));
    }

    [Fact]
    public void IntuitionGainSwapCanAlsoSwapBait()
    {
        var preset = new AHCustomPresetConfig("test");
        preset.SetIntuitionSwap(true, "target", 29717);
        var trigger = Assert.Single(preset.ExtraCfg!.Triggers);
        Assert.True(trigger.SwapBait);
        Assert.Equal(29717, trigger.BaitToSwap.Id);
    }

    [Fact]
    public void IntuitionSwapSerializesAutoHookTriggerSchemaWithoutLegacyFields()
    {
        var preset = new AHCustomPresetConfig("test");
        preset.SetIntuitionSwap(false, "pred");
        preset.ExtraCfg!.Triggers.Add(new AHExtraTrigger
        {
            ConditionSet = new AHConditionSet
            {
                Groups = [new AHConditionGroup { CombineMode = AHConditionGroup.CombineAny, Conditions = [AHCondition.FishCount(4869, 3, "<")] }],
            },
            SwapBait   = true,
            BaitToSwap = new AHBaitFishClass(2587u),
        });
        var json = Newtonsoft.Json.Linq.JObject.Parse(JsonConvert.SerializeObject(preset))["ExtraCfg"]!;
        Assert.Null(json["SwapPresetIntuitionGain"]);
        Assert.Null(json["SwapPresetIntuitionLost"]);
        var triggers = (Newtonsoft.Json.Linq.JArray)json["Triggers"]!;
        Assert.Equal(2, triggers.Count);
        Assert.Equal("pred", (string?)triggers[0]["PresetToSwap"]);
        Assert.True((bool)triggers[0]["ConditionSet"]!["g"]![0]!["c"]![0]!["p"]!["inv"]!);
        var count = triggers[1]["ConditionSet"]!["g"]![0]!;
        Assert.Equal(1, (int)count["m"]!);
        Assert.Equal("FishCountCD", (string?)count["c"]![0]!["t"]);
        Assert.Equal(4869u, (uint)count["c"]![0]!["p"]!["id"]!);
        Assert.Equal(3, (int)count["c"]![0]!["p"]!["val"]!);
        Assert.Equal("<", (string?)count["c"]![0]!["p"]!["op"]);
        Assert.Equal(2587, (int)triggers[1]["BaitToSwap"]!["Id"]!);
    }

    [Fact]
    public void IntuitionSwapPreservesExistingBaitConfiguration()
    {
        var extra = new AHExtraCfg { Enabled = true, ForceBaitSwap = true, ForcedBaitId = 12704 };
        var preset = new AHCustomPresetConfig("test") { ExtraCfg = extra };
        preset.SetIntuitionSwap(true, "gain");
        preset.SetIntuitionSwap(false, "lost");
        Assert.Same(extra, preset.ExtraCfg);
        Assert.Equal(12704u, extra.ForcedBaitId);
        Assert.True(extra.ForceBaitSwap);
        Assert.Collection(extra.Triggers,
            t => Assert.Equal("gain", t.PresetToSwap),
            t => Assert.Equal("lost", t.PresetToSwap));
    }

    [Fact]
    public void OptionalMoochPreservesOmittedExportRatherThanInventingConfiguration()
    {
        var config = new AHFishConfig(1) { Mooch = null };
        var json = JsonConvert.SerializeObject(config, new JsonSerializerSettings { NullValueHandling = NullValueHandling.Ignore });
        Assert.DoesNotContain("\"Mooch\"", json);
        config.Mooch = new AHAutoMooch(2);
        Assert.True(config.Mooch.Enabled);
        Assert.Equal(2u, config.Mooch.Id);
    }
}
