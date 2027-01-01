using System.Reflection.Emit;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using GatherBuddy.Config;
using GatherBuddy.Crafting;
using GatherBuddy.Plugin.Navigation;
using Newtonsoft.Json;
using Xunit;

namespace GatherBuddy.Compatibility.Tests;

public sealed class NavigationBackendCompatibilityTests
{
    [Fact]
    public void LegacyConfigWithoutBackendKeepsAuto()
    {
        var config = JsonConvert.DeserializeObject<Configuration>("""{ "Version": 19, "AutoGatherConfig": { "UseNavigation": true } }""")!;
        Assert.Equal(NavigationBackendPreference.Auto, config.NavigationBackend);
        Assert.True(config.AutoGatherConfig.UseNavigation);
    }

    [Fact]
    public void ExplicitBackendRoundTrips()
    {
        var config = JsonConvert.DeserializeObject<Configuration>("""{ "NavigationBackend": 3 }""")!;
        Assert.Equal(NavigationBackendPreference.MappingTheRealm, config.NavigationBackend);
        var again = JsonConvert.DeserializeObject<Configuration>(JsonConvert.SerializeObject(config))!;
        Assert.Equal(NavigationBackendPreference.MappingTheRealm, again.NavigationBackend);
    }

    [Fact]
    public void UnknownSavedBackendResolvesToAuto()
    {
        var config = JsonConvert.DeserializeObject<Configuration>("""{ "NavigationBackend": 99 }""")!;
        Assert.Equal(NavigationBackendPreference.Auto, NavigationBackendSelector.Normalize(config.NavigationBackend));
    }

    private static (PEReader Pe, MetadataReader Metadata, FileStream File) Open()
    {
        var file = File.OpenRead(typeof(CraftingQueueProgress).Assembly.Location);
        var pe = new PEReader(file);
        return (pe, pe.GetMetadataReader(), file);
    }

    private static TypeDefinitionHandle Type(MetadataReader metadata, string name)
        => Assert.Single(metadata.TypeDefinitions, h => metadata.GetString(metadata.GetTypeDefinition(h).Name) == name);

    private static string[] Calls(string typeName, string methodName)
    {
        var (pe, metadata, file) = Open();
        using (file)
        using (pe)
        {
            var method = Assert.Single(metadata.GetTypeDefinition(Type(metadata, typeName)).GetMethods(),
                h => metadata.GetString(metadata.GetMethodDefinition(h).Name) == methodName);
            return TeleportNativeBoundaryTests.Calls(pe, metadata, method).ToArray();
        }
    }

    [Fact]
    public void RetainerBellSettlementUsesOperationIdentity()
    {
        Assert.Contains("StopOperation", Calls("RetainerBellNavigator", "Settle"));
        Assert.Contains("IsOperationSettled", Calls("RetainerBellNavigator", "Settle"));
        Assert.Contains("CurrentOperationId", Calls("RetainerBellNavigator", "Update"));
    }

    [Fact]
    public void NextRepeatStartRetriesAutoRetainerBlockersAndResumeResetsTheSchedule()
    {
        Assert.Contains("ScheduleAutoRetainerStartRetry", Calls("CraftingGatherBridge", "TryStartFolderList"));
        Assert.Contains("DescribeCraftingStartBlocker", Calls("CraftingGatherBridge", "TryStartFolderList"));
        Assert.Contains("Blocked", Calls("CraftingGatherBridge", "ScheduleAutoRetainerStartRetry"));
        Assert.Contains("Reset", Calls("CraftingGatherBridge", "ResumeFolder"));
        Assert.Contains("TryStartFolderList", Calls("CraftingGatherBridge", "ResumeFolder"));
    }

    [Fact]
    public void AutoGatherWaitsForForeignMtrMovementIncludingStandaloneMoves()
    {
        Assert.Contains("IsForeignRouteActive", Calls("AutoGather", "DoAutoGather"));
        Assert.Contains("IsForeignMovementActive", Calls("VNavmesh", "IsForeignRouteActive"));
        Assert.Contains("IsMoving", Calls("VNavmesh", "IsNavigationBusy"));
    }

    [Fact]
    public void AutoRemovalWaitsForCombinedDemandOfSharedItems()
    {
        var remove = Calls("AutoGatherListsManager", "RemoveCompletedItemsFromEnabledLists");
        Assert.Contains("RefreshActiveItems", remove);
        Assert.Contains("IsCombinedDemandComplete", remove);
        Assert.Contains("GetInventoryDemandProgress", Calls("AutoGatherListsManager", "IsCombinedDemandComplete"));
    }

    [Fact]
    public void GatherOnlyButtonsPlanEveryRepeatOfTheCraftingList()
    {
        var footer = Calls("CraftingListEditor", "DrawQueueFooter");
        Assert.Contains("GetGatherMaterials", footer);       // Gather list (left-click).
        Assert.Contains("GetMissingGatherTargets", footer);  // Gather list (right-click).
        Assert.Contains("GetGatherMaterials", Calls("VulcanGatherPanel", "StartGatherOnly")); // Start Gather.
        Assert.Contains("CreateRepeatedPlanningSnapshot", Calls("CraftingListEditor", "GetGatherMaterials"));
        Assert.Contains("CreateRepeatedPlanningSnapshot", Calls("CraftingListEditor", "GetMissingGatherTargets"));
    }

    [Fact]
    public void ReduceAcquisitionRunsTargetedReductionOnly()
    {
        var loop = Calls("AutoGather", "DoAutoGather");
        Assert.Contains("TickTargetedReduction", loop);
        Assert.Contains("TryStartTargetedReduction", loop);
        Assert.Contains("HasPendingReduction", loop);
        var pass = Calls("TargetedReductionPass", "Tick");
        Assert.Contains("ReduceItem", pass);              // one exact bag slot
        Assert.DoesNotContain("Automatic", pass);         // never reduce everything
        Assert.DoesNotContain("ReduceFirstItem", pass);   // never the item selector's first row
        Assert.Contains("RefreshReductionTargets", Calls("AutoGather", "TickTargetedReduction"));
    }

    [Fact]
    public void GeneralReductionIsSkippedForVulcanReduceRuns()
    {
        Assert.Contains("SkipGeneralReduction", Calls("AutoGather", "AbortAutoGather"));
        Assert.Contains("SkipGeneralReduction", Calls("AutoGather", "DoAutoGather"));
        Assert.Contains("get_HasReductionTargets", Calls("AutoGather", "SkipGeneralReduction"));
    }

    [Fact]
    public void ReduceMaterialsUseSourceWindowsForTheTimedMarketBoardFallback()
    {
        Assert.Contains("TryGetNextReductionWindow", Calls("CraftingAcquisitionPort", "TryGetNextTimedWindow"));
        var reduction = Calls("CraftingAcquisitionPort", "TryGetNextReductionWindow");
        Assert.Contains("EarliestSourceWindow", reduction);
        Assert.Contains("TryGetNextTimedWindow", Calls("CraftingAcquisitionPort", "TimedWindowStillClosed"));
    }

    [Fact]
    public void GatherOnlyListsAddReduceSourcesWithoutTargetedReduction()
    {
        Assert.Contains("TryAddGatherOnlyReduceSources", Calls("CraftingGatherBridge", "BuildPersistentGatherList"));
        Assert.Contains("RefreshGatherOnlyPools", Calls("AutoGather", "DoAutoGather"));
        Assert.Contains("GetReduceItems", Calls("VulcanGatherPanel", "StartGatherOnly"));
        var refresh = Calls("CraftingGatherBridge", "RefreshGatherOnlyPools");
        Assert.Contains("PoolRemaining", refresh);
        Assert.DoesNotContain("TryAddReductionTarget", Calls("CraftingGatherBridge", "BuildPersistentGatherList"));
    }

    [Fact]
    public void ReductionGapsAreGuarded()
    {
        Assert.Contains("HasRoomForResult", Calls("TargetedReductionPass", "Tick"));        // full bags fail clearly
        Assert.Contains("get_Unlocked", Calls("CraftingAcquisitionPort", "CaptureSnapshot")); // locked: never planned
        Assert.Contains("get_Unlocked", Calls("CraftingListEditor", "GetReduceItems"));
        Assert.Contains("GetRetainerSnapshot", Calls("VulcanGatherPanel", "StartGatherOnly")); // retainer Aethersand counts
        Assert.Contains("GetTotalCount", Calls("CraftingGatherBridge", "PoolRowQuantity"));    // rows count like AutoGather
    }

    [Fact]
    public void ForeignSynthesisDoesNotLoopTheIdleStates()
        => Assert.Contains("IsSynthesisWindowOpen", Calls("CraftingGameInterop", "TransitionFromIdleBetween"));

    [Fact]
    public void QueueStopEndsItsMarketboardRun()
    {
        var stop = Calls("CraftingAcquisitionPort", "SettleMarketboardForRunStop");
        Assert.Contains("StopOwnedPurchaseFollowup", stop);
        Assert.Contains("StopMarketboardTraceBeforeSubmission", stop);
        Assert.Contains("Invoke", stop); // Lifestream.Abort / IsBusy delegates
        var cancel = Calls("VulcanWindow", "CancelMarketboardRun");
        Assert.Contains("CancelStandalonePurchase", cancel);
        Assert.Contains("StopFollowup", cancel);
        Assert.Contains("StopGuidedTraceBeforeSubmission", cancel);
    }

    [Fact]
    public void ReduceMaterialsMapToSourcesAndCompleteOnTheResult()
    {
        Assert.Contains("TryAddReductionTarget", Calls("CraftingGatherBridge", "CreateGatherListForMissingIngredients"));
        Assert.Contains("get_ReduceItems", Calls("CraftingQueueProcessor", "UpdateMaterialAcquisition"));
        Assert.Contains("HasSources", Calls("CraftingAcquisitionPort", "CaptureSnapshot"));
    }

    [Fact]
    public void RepairNavigationNeverRestartsDuringSearchOrForeignRoute()
    {
        Assert.Contains("IsForeignRouteActive", Calls("RepairNPCNavigator", "UpdateNavigating"));
        Assert.Contains("IsForeignRouteActive", Calls("RepairNPCNavigator", "StartVNavmeshNavigation"));
    }

    [Fact]
    public void NativeApproachesHandOffOnlyAfterSettlement()
    {
        var vendor = Calls("VendorNavigator", "UpdateNativeApproach");
        Assert.Contains("ApproachInteractable", vendor);
        Assert.Contains("OutcomeOf", vendor);
        Assert.Contains("IsOperationSettled", vendor);
        Assert.Contains("IsForeignRouteActive", vendor);
        Assert.Contains("IsOperationSettled", Calls("RepairNPCNavigator", "UpdateNativeApproach"));
        Assert.Contains("ApproachInteractable", Calls("RepairNPCNavigator", "StartMovement"));
        Assert.Contains("ApproachInteractable", Calls("RetainerBellNavigator", "StartNavigation"));
        Assert.Contains("OutcomeOf", Calls("RetainerBellNavigator", "Update"));
    }

    [Fact]
    public void NodeNativeApproachIsGatedAndSettlesBeforeInteraction()
    {
        Assert.Contains("TryNativeNodeApproach", Calls("AutoGather", "MoveToCloseNode"));
        Assert.Contains("HandleLandingAfterNativeStall", Calls("AutoGather", "MoveToCloseNode"));
        Assert.Contains("ForceLandAndDismount", Calls("AutoGather", "HandleLandingAfterNativeStall"));
        Assert.Contains("NativeResult", Calls("AutoGather", "HandleLandingAfterNativeStall"));
        var native = Calls("AutoGather", "TryNativeNodeApproach");

        Assert.Contains("ApproachInteractable", native);
        Assert.Contains("OutcomeOf", native);
        Assert.Contains("IsOperationSettled", native);
        Assert.Contains("IsReady", native);
        Assert.Contains("ShouldSkipNativeRetry", native);
        Assert.Contains("FindPinnedNativeNode", native);
        Assert.Contains("IsOperationExecuting", native);
        Assert.Contains("NativeNodeApproachMovement", native); // Fly / ground mount / walk.
        Assert.Contains("ShouldFly", Calls("AutoGather", "NativeNodeApproachMovement"));
        Assert.Contains("CanFlyHere", Calls("NodeApproachProbe", "Start"));
        Assert.Contains("Update", native); // Stall tracker sample.
        Assert.DoesNotContain("Stop", native); // Only StopOperation of its own operation.
        Assert.Contains("ApproachInteractable", Calls("NodeApproachProbe", "Start"));
    }

    [Fact]
    public void GroundCoordinateLegsOptIntoNativeMoveToAndFlightKeepsWaypoints()
    {
        var handle = Calls("AutoGather", "HandlePathfinding");
        Assert.Contains("MoveToGroundEndpoint", handle); // Plain ground legs: MTR MoveTo keeps planned jumps.
        Assert.Contains("Invoke", handle);               // Flight legs still follow their waypoints (Path.MoveTo delegate).
    }

    [Fact]
    public void NodeLandingFailureUsesThisOperationsFailureAndLandsBeforeOpening()
    {
        var native = Calls("AutoGather", "TryNativeNodeApproach");
        Assert.Contains("FailureOf", native);
        Assert.Contains("IsLandingFailure", native);
        var move = Calls("AutoGather", "MoveToCloseNode");
        Assert.Contains("HandleLandingRequirement", move);
        var requirement = Calls("AutoGather", "HandleLandingRequirement");
        Assert.Contains("MarkFailed", requirement); // Still airborne: skip the spawn, never open in flight.
        Assert.DoesNotContain("EnqueueNodeInteraction", requirement);
    }

    [Fact]
    public void DiademNpcUsesTheNativeInteractionApproachOnMappingTheRealm()
    {
        var native = Calls("AutoGather", "TryNativeDiademNpcApproach");
        Assert.Contains("ApproachInteractable", native);
        Assert.Contains("OutcomeOf", native);
        Assert.Contains("IsOperationSettled", native);
        Assert.Contains("IsReady", native);
        Assert.DoesNotContain("Stop", native); // Only StopOperation of its own operation.
        Assert.DoesNotContain("Force", native); // No Advanced Unstuck loop.
    }

    [Fact]
    public void AethernetSourceApproachLetsTheNativeRouteFinish()
    {
        Assert.Contains("UpdateNativeSourceApproach", Calls("VendorNavigator", "PrepareAethernetSource"));
        var source = Calls("VendorNavigator", "UpdateNativeSourceApproach");
        Assert.Contains("ApproachInteractable", source);
        Assert.Contains("IsOperationSettled", source);
        Assert.Contains("IsReady", source);
        Assert.DoesNotContain("Stop", source); // Only StopOperation of its own operation, via AbortSourceNativeApproach.
        Assert.Contains("ApproachInteractableById", Calls("VendorNavigator", "StartNativeIndexedApproach"));
    }

    [Fact]
    public void MovementOptionsMirrorMatchesMappingTheRealmContract()
    {
        // Dalamud converts the IPC payload by member name; these are MTR's IPC/MovementOptions.cs properties.
        string[] expected =
        [
            "ReplaceOwnRoute", "QueueIfBusy", "EnterHouse", "StayInZone", "Profile", "PreferCheapest", "PreferFastest",
            "MinimumPaidTravelSavingsSeconds", "UseMount", "UseMountRoulette", "MountId", "LandAndDismount", "UseFlight", "UseSprint",
            "MinMountDistance", "MinRunDistance", "UseAetherytes", "UseAethernet", "UseWarps", "UseChocoboPorter", "UseConnectionCheck",
            "MinimumGilReserve", "ExcludedAetheryteIds",
        ];
        var actual = typeof(MtrMovementOptions).GetProperties().Select(p => p.Name).ToArray();
        Assert.Equal(expected.Order(), actual.Order());
    }

    [Fact]
    public void NativeClientNeverBindsLegacyVnavmeshChannels()
    {
        var (pe, metadata, file) = Open();
        using (file)
        using (pe)
        {
            var strings = new List<string>();
            foreach (var handle in metadata.GetTypeDefinition(Type(metadata, "MappingTheRealmNative")).GetMethods())
            {
                var method = metadata.GetMethodDefinition(handle);
                if (method.RelativeVirtualAddress == 0)
                    continue;
                var il = pe.GetMethodBody(method.RelativeVirtualAddress).GetILReader();
                while (il.RemainingBytes > 0)
                {
                    var first = il.ReadByte();
                    var opcode = OpCodesByValue[first == 0xfe ? (ushort)(0xfe00 | il.ReadByte()) : first];
                    if (opcode.OperandType == OperandType.InlineString)
                    {
                        strings.Add(metadata.GetUserString((UserStringHandle)MetadataTokens.Handle(il.ReadInt32())));
                        continue;
                    }

                    il.Offset += opcode.OperandType switch
                    {
                        OperandType.InlineNone => 0,
                        OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar => 1,
                        OperandType.InlineVar => 2,
                        OperandType.InlineI8 or OperandType.InlineR => 8,
                        OperandType.InlineSwitch => il.ReadInt32() * 4,
                        _ => 4,
                    };
                }
            }

            var channels = strings.Where(s => s.Contains('.') && !s.Contains(' ')).ToArray();
            Assert.Contains("MappingTheRealm.MoveAlongPath", channels);
            Assert.Contains("MappingTheRealm.IsPathingForCaller", channels);
            Assert.Contains("MappingTheRealm.PathToInteractable", channels);
            Assert.DoesNotContain(strings, s => s.StartsWith("vnavmesh.", StringComparison.OrdinalIgnoreCase));
        }
    }

    private static readonly Dictionary<ushort, OpCode> OpCodesByValue = typeof(OpCodes).GetFields()
        .Select(f => f.GetValue(null)).OfType<OpCode>().ToDictionary(o => (ushort)o.Value);
}
