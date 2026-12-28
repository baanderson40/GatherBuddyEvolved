using Newtonsoft.Json;
using System;
using System.Collections.Generic;

namespace GatherBuddy.AutoHookIntegration.Models;

public class AHCustomPresetConfig
{
    [JsonProperty("UniqueId")]
    public Guid UniqueId { get; set; } = Guid.NewGuid();

    [JsonProperty("PresetName")]
    public string PresetName { get; set; } = string.Empty;

    [JsonProperty("ListOfBaits")]
    public List<AHHookConfig> ListOfBaits { get; set; } = [];

    [JsonProperty("ListOfMooch")]
    public List<AHHookConfig> ListOfMooch { get; set; } = [];

    [JsonProperty("ListOfFish")]
    public List<AHFishConfig> ListOfFish { get; set; } = [];

    [JsonProperty("AutoCastsCfg")]
    public AHAutoCastsConfig? AutoCastsCfg { get; set; }

    [JsonProperty("ExtraCfg")]
    public AHExtraCfg? ExtraCfg { get; set; }

    public AHCustomPresetConfig(string name)
    {
        PresetName = name;
    }

    /// <summary>
    /// Adds an Extra trigger that swaps to <paramref name="presetName"/> (and <paramref name="baitId"/> when non-zero) once
    /// Fisher's Intuition is gained (<paramref name="onGain"/>) or lost, resetting AutoHook's fish-caught counters.
    /// Any existing Extra configuration (such as Force Bait Swap) is kept.
    /// </summary>
    public void SetIntuitionSwap(bool onGain, string presetName, uint baitId = 0)
    {
        ExtraCfg ??= new AHExtraCfg();
        ExtraCfg.Enabled = true;
        ExtraCfg.Triggers.Add(new AHExtraTrigger
        {
            ConditionSet           = new AHConditionSet { Groups = [new AHConditionGroup { Conditions = [AHCondition.IntuitionActive(onGain)] }] },
            SwapPreset             = true,
            PresetToSwap           = presetName,
            SwapBait               = baitId != 0,
            BaitToSwap             = baitId != 0 ? new AHBaitFishClass(baitId) : new AHBaitFishClass(),
            ResetFishCaughtCounter = true,
        });
    }
}
