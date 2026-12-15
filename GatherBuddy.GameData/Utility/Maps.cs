using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using GatherBuddy.Interfaces;

namespace GatherBuddy.Utility;

public static class Maps
{
    public static int MarkerToMap(double coord, double scale)
        => (int)(2 * coord / scale + 100.9);

    public static int NodeToMap(double coord, double scale)
        => (int)(2 * coord + 2048 / scale + 100.9);

    public static int IntegerToInternal(int coord, double scale)
        => (int)(coord - 100 - 2048 / scale) / 2;

    public static unsafe void SetFlagMarker(AgentMap* instance, IMarkable location, uint iconId = 60561U)
    {
        instance->FlagMarkerCount = 0;
        var x = IntegerToInternal(location.IntegralXCoord, location.Territory.SizeFactor) - location.Territory.Data.Map.ValueNullable?.OffsetX ?? 0;
        var y = IntegerToInternal(location.IntegralYCoord, location.Territory.SizeFactor) - location.Territory.Data.Map.ValueNullable?.OffsetY ?? 0;
        instance->SetFlagMapMarker(location.Territory.Id, location.Territory.Data.Map.RowId, x, y, iconId);
    }

    public static bool HasGatheringMapLocation(IMarkable location)
        => location.IntegralXCoord != 100 && location.IntegralYCoord != 100
         && location.Territory.Data.Map.RowId != 0;

    public static unsafe void OpenGatheringMap(AgentMap* instance, IMarkable location, uint iconId, string label)
    {
        if (instance == null || location.Territory.Data.Map.ValueNullable is not { } map || map.RowId == 0)
        {
            return;
        }

        if (HasGatheringMapLocation(location))
        {
            var x = IntegerToInternal(location.IntegralXCoord, location.Territory.SizeFactor) - map.OffsetX;
            var y = IntegerToInternal(location.IntegralYCoord, location.Territory.SizeFactor) - map.OffsetY;
            instance->TempMapMarkerCount = 0;
            instance->AddGatheringTempMarker(x, y, location.Radius, iconId, 4u, label);
        }

        instance->OpenMap(map.RowId, location.Territory.Id, label, MapType.GatheringLog);
    }
}
