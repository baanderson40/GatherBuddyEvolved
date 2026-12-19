using Dalamud.Game.Command;
using Dalamud.Game.Text.SeStringHandling;
using GatherBuddy.Crafting;
using GatherBuddy.Enums;
using GatherBuddy.Marketboard;
using GatherBuddy.Plugin;
using GatherBuddy.Time;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;

namespace GatherBuddy;

public partial class GatherBuddy
{
    public const string IdentifyCommand = "identify";
    public const string GearChangeCommand = "gearchange";
    public const string TeleportCommand = "teleport";
    public const string MapMarkerCommand = "mapmarker";
    public const string AdditionalInfoCommand = "information";
    public const string SetWaymarksCommand = "waymarks";
    public const string AutoCommand = "auto";
    public const string AutoOnCommand = "auto on";
    public const string AutoOffCommand = "auto off";
    public const string FullIdentify = $"/gatherbuddy {IdentifyCommand}";
    public const string FullGearChange = $"/gatherbuddy {GearChangeCommand}";
    public const string FullTeleport = $"/gatherbuddy {TeleportCommand}";
    public const string FullMapMarker = $"/gatherbuddy {MapMarkerCommand}";
    public const string FullAdditionalInfo = $"/gatherbuddy {AdditionalInfoCommand}";
    public const string FullSetWaymarks = $"/gatherbuddy {SetWaymarksCommand}";
    public const string FullAuto = $"/gatherbuddy {AutoCommand}";
    public const string FullAutoOn = $"/gatherbuddy {AutoOnCommand}";
    public const string FullAutoOff = $"/gatherbuddy {AutoOffCommand}";

    private readonly Dictionary<string, CommandInfo> _commands = [];

    private void InitializeCommands()
    {
        _commands["/gbe"] = new CommandInfo(OnGatherBuddy)
        {
            HelpMessage = "Open the Gather Buddy Evolved interface.",
            ShowInHelp = true,
        };

        foreach (var alias in new[] { "/gatherbuddy", "/gbr" })
        {
            _commands[alias] = new CommandInfo(OnGatherBuddy) { ShowInHelp = false };
        }

        _commands["/gather"] = new CommandInfo(OnGather)
        {
            HelpMessage = "Mark the nearest node containing the item supplied, teleport to the nearest aetheryte and equip appropriate gear.\n"
              + "You can use 'alarm' to gather the last triggered alarm or 'next' to gather the same item as before, but in the next-best location.",
            ShowInHelp = true,
        };

        _commands["/gatherbtn"] = new CommandInfo(OnGatherBtn)
        {
            HelpMessage =
                "Mark the nearest botanist node containing the item supplied, teleport to the nearest aetheryte and equip appropriate gear.",
            ShowInHelp = true,
        };

        _commands["/gathermin"] = new CommandInfo(OnGatherMin)
        {
            HelpMessage =
                "Mark the nearest miner node containing the item supplied, teleport to the nearest aetheryte and equip appropriate gear.",
            ShowInHelp = true,
        };

        _commands["/gatherfish"] = new CommandInfo(OnGatherFish)
        {
            HelpMessage =
                "Mark the nearest fishing spot containing the fish supplied, teleport to the nearest aetheryte and equip fishing gear.",
            ShowInHelp = true,
        };

        _commands["/gathergroup"] = new CommandInfo(OnGatherGroup)
        {
            HelpMessage = "Teleport to the node of a group corresponding to current time. Use /gathergroup for more details.",
            ShowInHelp = true,
        };

        _commands["/gbc"] = new CommandInfo(OnGatherBuddyShort)
        {
            HelpMessage = "Some quick toggles for config options. Use without argument for help.",
            ShowInHelp = true,
        };

        _commands["/gatherdebug"] = new CommandInfo(OnGatherDebug)
        {
            ShowInHelp = false,
        };

        _commands["/vulcan"] = new CommandInfo(OnVulcan)
        {
            HelpMessage = "Open Vulcan, start work with craft, craft-list or craft-folder, or manage the latest command run with status and cancel.",
            ShowInHelp = true,
        };

        _commands["/vvendor"] = new CommandInfo(OnVendor)
        {
            HelpMessage = "Open Vulcan Vendors or use buylist, buy, status, or cancel.",
            ShowInHelp = true,
        };

        _commands["/vbuylist"] = new CommandInfo(OnVendorBuyList)
        {
            HelpMessage = "Open the Vulcan Vendor Buy List window.",
            ShowInHelp = true,
        };

        _commands["/vulcanmb"] = new CommandInfo(OnVulcanMarketboard)
        {
            HelpMessage = "Open the Vulcan Marketboard tab, or use buy, status, or cancel.",
            ShowInHelp = true,
        };

        _commands["/vmb"] = new CommandInfo(OnVulcanMarketboard)
        {
            HelpMessage = "Alias for /vulcanmb.",
            ShowInHelp = false,
        };

        _commands["/vcollect"] = new CommandInfo(OnCollectablesWindow)
        {
            HelpMessage = "Open the Collectables turn-in and purchase window.",
            ShowInHelp = true,
        };

#if DEBUG
        _commands["/ktkdebug_GatherBuddyReborn"] = new CommandInfo((_, _) =>
            Dalamud.Commands.ProcessCommand($"/ktkdebug_{InternalName}"))
        {
            ShowInHelp = false,
        };
#endif

        foreach (var (command, info) in _commands)
        {
            Dalamud.Commands.AddHandler(command, info);
        }
    }

    private void DisposeCommands()
    {
        foreach (var command in _commands.Keys)
        {
            Dalamud.Commands.RemoveHandler(command);
        }
    }

    private void OnGatherBuddy(string command, string arguments)
    {
        if (arguments.Equals("vulcan", StringComparison.OrdinalIgnoreCase))
        {
            _vulcanWindow?.Toggle();
            return;
        }

        if (arguments.Equals("unpin", StringComparison.OrdinalIgnoreCase))
        {
            foreach (var window in WindowSystem.Windows)
            {
                window.IsPinned = false;
            }

            Communicator.Print("Disabled pinning on all GatherBuddy windows.");
            return;
        }

        if (arguments.Equals("unclick", StringComparison.OrdinalIgnoreCase))
        {
            foreach (var window in WindowSystem.Windows)
            {
                window.IsClickthrough = false;
            }

            Communicator.Print("Disabled clickthrough on all GatherBuddy windows.");
            return;
        }

        if (!Executor.DoCommand(arguments))
        {
            Interface.Toggle();
        }
    }

    private void OnGather(string command, string arguments)
    {
        if (arguments.Length == 0)
        {
            Communicator.NoItemName(command, "item");
        }
        else
        {
            Executor.GatherItemByName(arguments);
        }
    }

    private void OnGatherBtn(string command, string arguments)
    {
        if (arguments.Length == 0)
        {
            Communicator.NoItemName(command, "item");
        }
        else
        {
            Executor.GatherItemByName(arguments, GatheringType.Botanist);
        }
    }

    private void OnGatherMin(string command, string arguments)
    {
        if (arguments.Length == 0)
        {
            Communicator.NoItemName(command, "item");
        }
        else
        {
            Executor.GatherItemByName(arguments, GatheringType.Miner);
        }
    }

    private void OnGatherFish(string command, string arguments)
    {
        if (arguments.Length == 0)
        {
            Communicator.NoItemName(command, "fish");
        }
        else
        {
            Executor.GatherFishByName(arguments);
        }
    }

    private void OnGatherGroup(string command, string arguments)
    {
        if (arguments.Length == 0)
        {
            Communicator.Print(GatherGroupManager.CreateHelp());
            return;
        }

        var argumentParts = arguments.Split();
        var minute = (Time.EorzeaMinuteOfDay + (argumentParts.Length < 2 ? 0 : int.TryParse(argumentParts[1], out var offset) ? offset : 0))
          % RealTime.MinutesPerDay;
        if (!GatherGroupManager.TryGetValue(argumentParts[0], out var group))
        {
            Communicator.NoGatherGroup(argumentParts[0]);
            return;
        }

        var node = group.CurrentNode((uint)minute);
        if (node == null)
        {
            Communicator.NoGatherGroupItem(argumentParts[0], minute);
        }
        else
        {
            if (node.Annotation.Length > 0)
            {
                Communicator.Print(node.Annotation);
            }

            if (node.PreferLocation == null)
            {
                Executor.GatherItem(node.Item);
            }
            else
            {
                Executor.GatherLocation(node.PreferLocation);
            }
        }
    }

    private void OnGatherBuddyShort(string command, string arguments)
    {
        switch (arguments.ToLowerInvariant())
        {
            case "window":
                Config.ShowGatherWindow = !Config.ShowGatherWindow;
                break;
            case "alarm":
                if (Config.AlarmsEnabled)
                {
                    AlarmManager.Disable();
                }
                else
                {
                    AlarmManager.Enable();
                }

                break;
            case "spear":
                Config.ShowSpearfishHelper = !Config.ShowSpearfishHelper;
                break;
            case "fish":
                Config.ShowFishTimer = !Config.ShowFishTimer;
                break;
            case "edit":
                if (!Config.FishTimerEdit)
                {
                    Config.ShowFishTimer = true;
                    Config.FishTimerEdit = true;
                }
                else
                {
                    Config.FishTimerEdit = false;
                }

                break;
            case "unlock":
                Config.MainWindowLockResize = false;
                break;
            case "collect":
                CollectableManager.Start();
                return;
            case "collectstop":
                CollectableManager.Stop();
                return;
            default:
                var shortHelpString = new SeStringBuilder().AddText("Use ").AddColoredText(command, Config.SeColorCommands)
                    .AddText(" with one of the following arguments:\n")
                    .AddColoredText("        window", Config.SeColorArguments).AddText(" - Toggle the Gather Window on or off.\n")
                    .AddColoredText("        alarm", Config.SeColorArguments).AddText(" - Toggle Alarms on or off.\n")
                    .AddColoredText("        spear", Config.SeColorArguments).AddText(" - Toggle the Spearfishing Helper on or off.\n")
                    .AddColoredText("        fish", Config.SeColorArguments).AddText(" - Toggle the Fish Timer window on or off.\n")
                    .AddColoredText("        edit", Config.SeColorArguments).AddText(" - Toggle edit mode for the fish timer.\n")
                    .AddColoredText("        unlock", Config.SeColorArguments).AddText(" - Unlock the main window size.")
                    .BuiltString;
                Communicator.Print(shortHelpString);
                return;
        }

        Config.Save();
    }

    private void OnVulcan(string command, string arguments)
    {
        var trimmed = arguments.Trim();
        if (trimmed.Length == 0)
        {
            _vulcanWindow?.Toggle();
            return;
        }

        if (trimmed.Equals("status", StringComparison.OrdinalIgnoreCase))
        {
            if (Ipc?.CraftingLists.GetCommandStatus() is { } run)
                Communicator.Print($"Vulcan [{run.State}/{run.Phase}] Batch {run.Batch}/{run.BatchCount}, "
                    + $"{run.ConfirmedCrafts:N0} crafts confirmed, {run.CurrentBatchRemaining:N0} remaining in this batch. {run.Message}");
            else Communicator.Print("No crafting run has been started by command.");
            return;
        }
        if (trimmed.Equals("cancel", StringComparison.OrdinalIgnoreCase))
        {
            Communicator.Print(Ipc?.CraftingLists.CancelCommand() == true
                ? "Crafting cancellation requested; waiting for in-flight work."
                : "No command crafting run to cancel.");
            return;
        }

        var parts = trimmed.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts[0].Equals("craft", StringComparison.OrdinalIgnoreCase))
        {
            OnVulcanCraft(parts);
            return;
        }
        if (parts[0].Equals("craft-list", StringComparison.OrdinalIgnoreCase))
        {
            OnVulcanCraftList(trimmed[parts[0].Length..].Trim());
            return;
        }

        if (parts[0].Equals("craft-folder", StringComparison.OrdinalIgnoreCase))
        {
            OnVulcanCraftFolder(trimmed[parts[0].Length..].Trim());
            return;
        }

        _vulcanWindow?.OpenToList(trimmed);
    }

    private void OnVendor(string command, string arguments)
    {
        var input = arguments.Trim();
        if (input.Equals("buylist", StringComparison.OrdinalIgnoreCase))
        {
            _vendorBuyListWindow?.Open();
            return;
        }

        if (input.Length == 0)
        {
            _vulcanWindow?.OpenToVendors();
            return;
        }
        if (Ipc?.VendorPurchases is not { } orders)
        {
            Communicator.PrintError("Vendor purchase service is unavailable.");
            return;
        }
        if (input.Equals("status", StringComparison.OrdinalIgnoreCase))
        {
            Communicator.Print(orders.GetCommandStatus() ?? "No NPC vendor purchase has been started by command.");
            return;
        }
        if (input.Equals("cancel", StringComparison.OrdinalIgnoreCase))
        {
            Communicator.Print(orders.CancelCommand()
                ? "Vendor cancellation requested; waiting for any submitted purchase."
                : "No command vendor purchase to cancel.");
            return;
        }
        if (!MarketboardOrderCommand.TryTokenize(input, out var tokens) || tokens.Count != 4
            || !tokens[0].Equals("buy", StringComparison.OrdinalIgnoreCase)
            || !uint.TryParse(tokens[2], NumberStyles.None, CultureInfo.InvariantCulture, out var quantity)
            || quantity is 0 or > int.MaxValue
            || !ulong.TryParse(tokens[3], NumberStyles.None, CultureInfo.InvariantCulture, out var maximumGil) || maximumGil == 0)
        {
            Communicator.PrintError("/vvendor buy <item ID or \"exact item name\"> <quantity> <max gil>");
            return;
        }

        var items = Dalamud.GameData.GetExcelSheet<Lumina.Excel.Sheets.Item>();
        uint itemId;
        if (!uint.TryParse(tokens[1], NumberStyles.None, CultureInfo.InvariantCulture, out itemId))
        {
            var matches = items?.Where(item => item.Name.ExtractText().Equals(tokens[1], StringComparison.OrdinalIgnoreCase))
                .Take(2).ToArray() ?? [];
            if (matches.Length != 1)
            {
                Communicator.PrintError(matches.Length == 0 ? "No exact item name matched." : "Item name is ambiguous; use its ID.");
                return;
            }
            itemId = matches[0].RowId;
        }
        if (itemId == 0 || items?.TryGetRow(itemId, out _) != true)
        {
            Communicator.PrintError("Item ID was not found.");
            return;
        }
        using var reply = JsonDocument.Parse(orders.StartCommand(itemId, quantity, maximumGil));
        if (reply.RootElement.GetProperty("accepted").GetBoolean())
            Communicator.Print($"NPC vendor purchase queued, cap {maximumGil:N0} gil. Use /vvendor status or /vvendor cancel.");
        else Communicator.PrintError(reply.RootElement.GetProperty("error").GetString() ?? "Vendor purchase rejected.");
    }

    private void OnVendorBuyList(string command, string arguments)
        => _vendorBuyListWindow?.Open();

    private void OnVulcanMarketboard(string command, string arguments)
    {
        var input = arguments.Trim();
        if (input.Length == 0)
        {
            _vulcanWindow?.OpenToMarketboard();
            return;
        }
        if (Ipc?.MarketboardOrders is not { } orders)
        {
            Communicator.PrintError("Market Board purchase service is unavailable.");
            return;
        }
        if (input.Equals("status", StringComparison.OrdinalIgnoreCase))
        {
            if (orders.CommandStatus() is { } status) PrintMarketboardOrder(status);
            else Communicator.Print("No Market Board purchase has been started by command.");
            return;
        }
        if (input.Equals("cancel", StringComparison.OrdinalIgnoreCase))
        {
            Communicator.Print(orders.CancelCommand()
                ? "Market Board cancellation requested; any submitted stack will be reconciled."
                : "No command Market Board purchase to cancel.");
            return;
        }
        if (!MarketboardOrderCommand.TryParseBuy(input, out var request))
        {
            Communicator.PrintError(MarketboardOrderCommand.Usage);
            return;
        }
        if (!orders.StartCommand(request!, out var reason)) Communicator.PrintError(reason);
        else Communicator.Print("Market Board purchase queued. Use /vmb status or /vmb cancel.");
    }

    private static void PrintMarketboardOrder(MarketboardOrderView status)
    {
        var message = $"Market Board [{status.Outcome?.ToString() ?? status.Phase.ToString()}]: {status.Message} "
            + $"Confirmed {status.ConfirmedQuantity:N0}/{status.RequestedQuantity:N0} for {status.ConfirmedGil:N0} gil "
            + $"(cap {status.EffectiveMaximumGil:N0}).";
        if (status.Outcome is MarketboardOrderOutcome.Failed or MarketboardOrderOutcome.Uncertain
            or MarketboardOrderOutcome.PartiallyFulfilled || status.CleanupSucceeded == false)
            Communicator.PrintError(message);
        else
            Communicator.Print(message);
    }

    private void OnCollectablesWindow(string command, string arguments)
        => CollectablesWindow?.Open();

    private void OnVulcanCraft(string[] parts)
    {
        if (parts.Length < 2)
        {
            Communicator.Print("/vulcan craft <recipeId | itemName> [quantity]");
            return;
        }

        var rest = parts[1..];
        var quantity = 1;
        string recipeArg;

        if (rest.Length >= 2 && int.TryParse(rest[^1], out var qty) && qty > 0)
        {
            quantity = qty;
            recipeArg = string.Join(" ", rest[..^1]);
        }
        else
        {
            recipeArg = string.Join(" ", rest);
        }

        Lumina.Excel.Sheets.Recipe? recipe = null;
        if (uint.TryParse(recipeArg, out var recipeId))
        {
            recipe = RecipeManager.GetRecipe(recipeId);
            if (recipe == null)
            {
                Communicator.Print($"No recipe found with ID {recipeId}.");
                return;
            }
        }
        else
        {
            var matches = RecipeManager.FindByItemName(recipeArg);
            if (matches.Count == 0)
            {
                Communicator.Print($"No recipe found matching '{recipeArg}'.");
                return;
            }

            if (matches.Count > 1)
            {
                Communicator.Print($"Multiple recipes match '{recipeArg}'. Use the recipe ID:");
                var classJobSheet = Dalamud.GameData.GetExcelSheet<Lumina.Excel.Sheets.ClassJob>();
                foreach (var m in matches)
                {
                    var jobAbbr = classJobSheet?.GetRow(m.CraftType.RowId + 8).Abbreviation.ExtractText() ?? "??";
                    Communicator.Print($"  {m.ItemResult.Value.Name.ExtractText()} [{jobAbbr}] - ID: {m.RowId}");
                }
                return;
            }

            recipe = matches[0];
        }

        var itemName = recipe.Value.ItemResult.Value.Name.ExtractText();
        var reason = "Crafting run service is unavailable.";
        if (Ipc?.CraftingLists.StartCommandRecipe(recipe.Value.RowId, quantity, out reason) == true)
            Communicator.Print($"Queued: {itemName} x{quantity}. Use /vulcan status or /vulcan cancel.");
        else Communicator.PrintError(reason);
    }

    private void OnVulcanCraftFolder(string argument)
    {
        if (!CraftingFolderCommand.TryParse(argument, out var path, out var includeSubfolders, out var error))
        {
            Communicator.Print(error);
            return;
        }

        if (!CraftingListManager.TryResolveFolderPath(path, out var folder))
        {
            Communicator.Print($"No crafting folder found at '{path}'.");
            return;
        }

        var runnable = CraftingListManager.GetListsForFolderRun(folder, includeSubfolders).Count(CraftingGatherBridge.HasFolderWork);
        if (runnable == 0)
        {
            Communicator.Print($"Crafting folder '{folder}' has no lists with enabled recipes"
                + (includeSubfolders ? "." : "; add --include-subfolders to include nested lists."));
            return;
        }

        var reason = "Crafting run service is unavailable.";
        if (Ipc?.CraftingLists.StartCommandFolder(folder, includeSubfolders, out reason) == true)
            Communicator.Print($"Queued crafting folder '{folder}' ({runnable} {(runnable == 1 ? "list" : "lists")}). Use /vulcan status or /vulcan cancel.");
        else Communicator.PrintError(reason);
    }

    private void OnVulcanCraftList(string argument)
    {
        if (argument.Length == 0)
        {
            Communicator.Print("/vulcan craft-list <list ID | exact list name>");
            return;
        }

        CraftingListDefinition? list = null;
        if (int.TryParse(argument, out var listId))
        {
            list = CraftingListManager.GetListByID(listId);
            if (list == null)
            {
                Communicator.Print($"No crafting list found with ID {listId}.");
                return;
            }
        }
        else
        {
            var matches = new List<CraftingListDefinition>();
            foreach (var candidate in CraftingListManager.Lists)
            {
                if (candidate.Name.Equals(argument, StringComparison.OrdinalIgnoreCase))
                    matches.Add(candidate);
            }

            if (matches.Count == 0)
            {
                Communicator.Print($"No crafting list found with the exact name '{argument}'.");
                return;
            }

            if (matches.Count > 1)
            {
                Communicator.Print($"Multiple crafting lists match '{argument}'. Use a list ID:");
                foreach (var match in matches)
                    Communicator.Print($"  {match.Name} - ID: {match.ID}");
                return;
            }

            list = matches[0];
        }

        if (list.Recipes.Count == 0)
        {
            Communicator.Print($"Crafting list '{list.Name}' (ID: {list.ID}) is empty.");
            return;
        }

        var reason = "Crafting run service is unavailable.";
        if (Ipc?.CraftingLists.StartCommandList(list.ID, out reason) == true)
            Communicator.Print($"Queued crafting list '{list.Name}' (ID: {list.ID}). Use /vulcan status or /vulcan cancel.");
        else Communicator.PrintError(reason);
    }

    private static void OnGatherDebug(string command, string arguments)
    {
        var parts = arguments.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var subcommand = parts.Length > 0 ? parts[0].ToLowerInvariant() : "";

        Communicator.Print($"[Debug] Subcommand: '{subcommand}', Args: '{arguments}'");

        switch (subcommand)
        {
            case "findrecipe":
                if (parts.Length < 2)
                {
                    Communicator.Print("Usage: /gatherdebug findrecipe <itemName>\n" +
                        "Example: /gatherdebug findrecipe Rarefied Sykon");
                    return;
                }

                var searchName = string.Join(" ", parts, 1, parts.Length - 1);
                var recipeSheet = Dalamud.GameData.GetExcelSheet<Lumina.Excel.Sheets.Recipe>();
                if (recipeSheet == null)
                {
                    Communicator.Print("Failed to load recipe sheet");
                    return;
                }

                var matches = new List<Lumina.Excel.Sheets.Recipe>(10);
                foreach (var candidate in recipeSheet)
                {
                    if (!candidate.ItemResult.Value.Name.ExtractText().Contains(searchName, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    matches.Add(candidate);
                    if (matches.Count == 10)
                    {
                        break;
                    }
                }

                if (matches.Count == 0)
                {
                    Communicator.Print($"No recipes found matching '{searchName}'");
                }
                else
                {
                    Communicator.Print($"Found {matches.Count} recipe(s) matching '{searchName}':");
                    foreach (var recipe in matches)
                    {
                        var itemName = recipe.ItemResult.Value.Name.ExtractText();
                        Communicator.Print($"  {itemName} - Recipe ID: {recipe.RowId}");
                    }
                }
                return;

            case "recipenote":
                if (parts.Length < 3)
                {
                    Communicator.Print("Usage: /gatherdebug recipenote <ingredientIndex> <clickCount> [hq] [open|recipeId]\n" +
                        "Example: /gatherdebug recipenote 0 5 hq       (click ingredient 0, 5 times HQ)\n" +
                        "Example: /gatherdebug recipenote 0 5 hq open  (open Recipe Note, then click)\n" +
                        "Example: /gatherdebug recipenote 0 5 hq 30503 (open recipe 30503, then click)");
                    return;
                }

                if (!uint.TryParse(parts[1], out var index))
                {
                    Communicator.Print($"Invalid ingredient index: {parts[1]}");
                    return;
                }

                if (!int.TryParse(parts[2], out var count))
                {
                    Communicator.Print($"Invalid click count: {parts[2]}");
                    return;
                }

                var isHQ = parts.Length > 3 && parts[3].Equals("hq", StringComparison.OrdinalIgnoreCase);
                var autoOpen = Array.Exists(parts, p => p.Equals("open", StringComparison.OrdinalIgnoreCase));

                uint recipeId = 0;
                // Check if last arg is a recipe ID (number > 1000)
                if (parts.Length > 3)
                {
                    var lastArg = parts[^1];
                    if (uint.TryParse(lastArg, out var id) && id > 1000)
                    {
                        recipeId = id;
                        autoOpen = true; // Implies open
                    }
                }

                Crafting.CraftingGameInterop.DebugClickRecipeNote(index, count, isHQ, autoOpen, recipeId);
                return;

            case "wary":
                Dalamud.ToastGui.ShowQuest("The fish have become wary of your presence. It might be time to shift your position...");
                Communicator.Print("Debug: Triggered 'wary' quest toast [EN] (ID 5517)");
                break;
            case "amiss":
                Dalamud.ToastGui.ShowQuest("The fish sense something amiss. Perhaps it is time to try another location.");
                Communicator.Print("Debug: Triggered 'amiss' quest toast [EN] (ID 3516)");
                break;
            case "wary-de":
                Dalamud.ToastGui.ShowQuest("Die Fische in der Umgebung sind auf dich aufmerksam geworden. Besser, du wechselst den Ort ...");
                Communicator.Print("Debug: Triggered 'wary' quest toast [DE] (ID 5517)");
                break;
            case "amiss-de":
                Dalamud.ToastGui.ShowQuest("Die Fische sind misstrauisch und kommen keinen Ilm näher. Versuch es lieber an einer anderen Stelle.");
                Communicator.Print("Debug: Triggered 'amiss' quest toast [DE] (ID 3516)");
                break;
            case "wary-fr":
                Dalamud.ToastGui.ShowQuest("Les poissons des environs commencent à se méfier de vous. Il est temps d'aller voir ailleurs...");
                Communicator.Print("Debug: Triggered 'wary' quest toast [FR] (ID 5517)");
                break;
            case "amiss-fr":
                Dalamud.ToastGui.ShowQuest("Les poissons sont devenus méfiants. Vous devriez aller pêcher dans un autre endroit.");
                Communicator.Print("Debug: Triggered 'amiss' quest toast [FR] (ID 3516)");
                break;
            case "wary-jp":
                Dalamud.ToastGui.ShowQuest("周辺の魚が警戒し始めている。そろそろ移動した方が良さそうだ……");
                Communicator.Print("Debug: Triggered 'wary' quest toast [JP] (ID 5517)");
                break;
            case "amiss-jp":
                Dalamud.ToastGui.ShowQuest("魚たちに警戒されてしまったようだ……。少し場所を変えたほうがいいだろう。");
                Communicator.Print("Debug: Triggered 'amiss' quest toast [JP] (ID 3516)");
                break;
            case "repair":
                Communicator.Print("[Debug] Forcing repair mode for testing...");
                Crafting.CraftingGatherBridge.TestRepairSystem();
                break;
            case "repairstop":
                Communicator.Print("[Debug] Stopping repair test...");
                Crafting.CraftingGatherBridge.StopQueue();
                Crafting.CraftingTasks.StopNavigation();
                break;
            case "repairnpcs":
                var repairNPCs = Crafting.RepairNPCHelper.RepairNPCs;
                if (repairNPCs.Count == 0)
                {
                    Communicator.Print("[Debug] No repair NPCs found. Run /gatherdebug repairpopulate first.");
                }
                else
                {
                    Communicator.Print($"[Debug] Found {repairNPCs.Count} repair NPCs:");
                    for (var npcIndex = 0; npcIndex < repairNPCs.Count && npcIndex < 10; npcIndex++)
                    {
                        var npc = repairNPCs[npcIndex];
                        var territorySheet = Dalamud.GameData.GetExcelSheet<Lumina.Excel.Sheets.TerritoryType>();
                        var territory = territorySheet?.GetRow(npc.TerritoryType);
                        var placeName = territory?.PlaceName.ValueNullable?.Name.ExtractText() ?? "Unknown";
                        Communicator.Print($"  {npc.Name} - {placeName} ({npc.TerritoryType})");
                    }
                    if (repairNPCs.Count > 10)
                    {
                        Communicator.Print($"  ... and {repairNPCs.Count - 10} more");
                    }
                }
                break;
            case "repairpopulate":
                Communicator.Print("[Debug] Populating repair NPCs (this may take a moment)...");
                System.Threading.Tasks.Task.Run(() =>
                {
                    try
                    {
                        Crafting.RepairNPCHelper.PopulateRepairNPCs();
                        Communicator.Print($"[Debug] Populated {Crafting.RepairNPCHelper.RepairNPCs.Count} repair NPCs");
                    }
                    catch (Exception ex)
                    {
                        Communicator.Print($"[Debug] Error: {ex.Message}");
                    }
                });
                break;
            default:
                DebugMode = !DebugMode;
                break;
        }
    }
}
