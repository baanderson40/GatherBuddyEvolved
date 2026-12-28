using Newtonsoft.Json;
using System.Collections.Generic;

namespace GatherBuddy.AutoHookIntegration.Models;

public class AHConditionSet
{
    [JsonProperty("m")]
    public int CombineMode { get; set; }

    [JsonProperty("g")]
    public List<AHConditionGroup> Groups { get; set; } = [];

    [JsonProperty("e")]
    public string? Expression { get; set; }
}

public class AHConditionGroup
{
    public const int CombineAny = 1;

    [JsonProperty("m")]
    public int CombineMode { get; set; }

    [JsonProperty("c")]
    public List<AHCondition> Conditions { get; set; } = [];

    [JsonProperty("a")]
    public bool Enabled { get; set; } = true;
}

public class AHCondition
{
    [JsonProperty("t")]
    public string Type { get; set; }

    [JsonProperty("p")]
    public Dictionary<string, object> Parameters { get; set; }

    [JsonProperty("e")]
    public bool Enabled { get; set; } = true;

    public AHCondition(string type, Dictionary<string, object> parameters)
    {
        Type = type;
        Parameters = parameters;
    }

    /// <summary>AutoHook <c>IntuitionActiveCD</c>: true while Fisher's Intuition is up, or while it is down when <paramref name="active"/> is false.</summary>
    public static AHCondition IntuitionActive(bool active)
        => new("IntuitionActiveCD", active ? [] : new Dictionary<string, object> { ["inv"] = true });

    /// <summary>AutoHook <c>FishCountCD</c>: fish-caught counter for <paramref name="fishId"/> compared with <paramref name="count"/>.</summary>
    public static AHCondition FishCount(uint fishId, int count, string op)
        => new("FishCountCD", new Dictionary<string, object>
        {
            ["id"]  = fishId,
            ["val"] = count,
            ["op"]  = op,
        });
}
