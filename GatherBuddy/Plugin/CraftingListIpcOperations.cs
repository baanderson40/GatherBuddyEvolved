using GatherBuddy.Crafting;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

namespace GatherBuddy.Plugin;

internal sealed class CraftingListIpcOperations : IDisposable
{
    private const int MaximumHistory = 64;
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private readonly object _gate = new();
    private readonly Dictionary<Guid, StartOperation> _operations = [];
    private readonly Queue<Guid> _order = [];
    private StartOperation? _lastCommand;
    private ulong _characterId;
    private bool _disposed;

    private sealed class StartOperation(int? listId, uint? recipeId = null, int quantity = 1, string? folderPath = null, bool includeSubfolders = false)
    {
        public string? FolderPath { get; } = folderPath;
        public bool IncludeSubfolders { get; } = includeSubfolders;
        public TrackedCraftingRun Run { get; } = new(Guid.NewGuid());
        public Guid Id => Run.Id;
        public int? ListId { get; } = listId;
        public uint? RecipeId { get; } = recipeId;
        public int Quantity { get; } = quantity;
        public ulong CharacterId { get; set; }
        public bool Admitted { get; set; }
        public string State { get; set; } = "Queued";
        public string? Message { get; set; }
    }

    public string Start(int listId) => Enqueue(new(listId), fromCommand: false);

    public string StartRecipe(uint recipeId, int quantity)
        => recipeId == 0 || quantity <= 0
            ? Error("InvalidRequest", "Provide a recipe ID and positive quantity.")
            : Enqueue(new(null, recipeId, quantity), fromCommand: false);

    public string StartFolder(string folderPath, bool includeSubfolders)
    {
        var path = CraftingListManager.NormalizeFolderPath(folderPath);
        return path.Length == 0
            ? Error("InvalidRequest", "Provide a crafting folder path.")
            : Enqueue(new(null, null, 1, path, includeSubfolders), fromCommand: false);
    }

    public bool StartCommandFolder(string folderPath, bool includeSubfolders, out string reason)
        => TryEnqueue(new(null, null, 1, CraftingListManager.NormalizeFolderPath(folderPath), includeSubfolders),
            fromCommand: true, out _, out reason);

    public bool StartCommandList(int listId, out string reason)
        => TryEnqueue(new(listId), fromCommand: true, out _, out reason);

    public bool StartCommandRecipe(uint recipeId, int quantity, out string reason)
        => TryEnqueue(new(null, recipeId, quantity), fromCommand: true, out _, out reason);

    private string Enqueue(StartOperation operation, bool fromCommand)
    {
        if (!TryEnqueue(operation, fromCommand, out var code, out var reason)) return Error(code, reason);
        if (operation.FolderPath is { } folderPath)
            return Serialize(new { accepted = true, operationId = operation.Id, folderPath, includeSubfolders = operation.IncludeSubfolders, state = "Queued" });
        return operation.RecipeId is { } recipeId
            ? Serialize(new { accepted = true, operationId = operation.Id, recipeId, quantity = operation.Quantity, state = "Queued" })
            : Serialize(new { accepted = true, operationId = operation.Id, listId = operation.ListId, state = "Queued" });
    }

    private bool TryEnqueue(StartOperation operation, bool fromCommand, out string code, out string reason)
    {
        lock (_gate)
        {
            code = reason = string.Empty;
            if (_disposed)
            {
                code = "Unavailable";
                reason = "Crafting-list IPC is shutting down.";
                return false;
            }

            Prune();
            if (_operations.Values.Any(candidate => candidate.State is "Queued" or "Starting") || _operations.Count >= MaximumHistory)
            {
                code = "Busy";
                reason = "A crafting start request is already queued or run history is full.";
                return false;
            }

            operation.CharacterId = _characterId;
            _operations.Add(operation.Id, operation);
            _order.Enqueue(operation.Id);
            if (fromCommand) _lastCommand = operation;
            return true;
        }
    }

    public CraftingRunStatus? GetCommandStatus()
    {
        lock (_gate) return _lastCommand?.Run.Status;
    }

    public bool CancelCommand()
    {
        lock (_gate)
        {
            if (_lastCommand is not { Run.IsTerminal: false } command) return false;
            command.Run.RequestCancel();
            return true;
        }
    }

    public string GetRun(string operationId, bool result)
    {
        if (!Guid.TryParse(operationId, out var id)) return Serialize(new { found = false, errorCode = "InvalidOperationId" });
        lock (_gate)
        {
            if (!_operations.TryGetValue(id, out var operation)) return Serialize(new { found = false, errorCode = "NotFound" });
            var status = operation.Run.Status;
            if (!result) return Serialize(new { found = true, cancelRequested = operation.Run.CancelRequested, status });
            return status.AccountingCertain.HasValue
                ? Serialize(new { found = true, available = true, operationId = id, result = status })
                : Serialize(new { found = true, available = false, operationId = id, state = status.State });
        }
    }

    public string CancelRun(string operationId)
    {
        if (!Guid.TryParse(operationId, out var id)) return Error("InvalidOperationId", "Invalid crafting operation ID.");
        lock (_gate)
        {
            if (!_operations.TryGetValue(id, out var operation)) return Error("NotFound", "Unknown crafting operation.");
            if (operation.Run.IsTerminal) return Error("AlreadyFinished", "Crafting operation already finished.");
            operation.Run.RequestCancel();
            return Serialize(new { accepted = true, operationId = id, cancelRequested = true });
        }
    }

    public string GetStatus(string operationId)
    {
        if (!Guid.TryParse(operationId, out var id))
            return JsonSerializer.Serialize(new { found = false, errorCode = "InvalidOperationId" }, JsonOptions);

        lock (_gate)
        {
            if (!_operations.TryGetValue(id, out var operation))
                return JsonSerializer.Serialize(new { found = false, errorCode = "NotFound" }, JsonOptions);
            return JsonSerializer.Serialize(new
            {
                found = true,
                operationId = operation.Id,
                listId = operation.ListId,
                folderPath = operation.FolderPath,
                state = operation.State,
                message = operation.State == "Queued" ? operation.Run.Status.Message : operation.Message,
            }, JsonOptions);
        }
    }

    public void Update()
    {
        StartOperation? operation;
        lock (_gate)
        {
            if (_disposed) return;
            _characterId = Dalamud.PlayerState.ContentId;
            operation = _operations.Values.FirstOrDefault(candidate => candidate.State == "Queued");
            if (operation == null) return;
            if (operation.Admitted)
            {
                if (operation.Run.HasStarted)
                {
                    operation.State = "Started";
                    operation.Message = "Gather + Craft started using the saved list's settings.";
                }
                else if (operation.Run.IsTerminal)
                {
                    operation.State = "Rejected";
                    operation.Message = operation.Run.Status.Message;
                }
                return;
            }
            if (!operation.Run.CancelRequested && operation.CharacterId != 0 && operation.CharacterId != _characterId)
            {
                operation.Run.Observe(null, 1, "Queued", "WaitingForInventory", "Waiting for the character that queued this list.");
                return;
            }
            operation.State = "Starting";
        }

        try
        {
            if (operation.Run.CancelRequested)
            {
                Finish(operation, "Rejected", "Cancelled before crafting began.", "Cancelled");
                return;
            }
            if (operation.CharacterId == 0 || operation.CharacterId != _characterId)
            {
                Finish(operation, "Rejected", "The character that queued crafting is unavailable.");
                return;
            }
            bool started;
            if (operation.FolderPath is { } folderPath)
            {
                var manager = GatherBuddy.CraftingListManager;
                if (!manager.TryResolveFolderPath(folderPath, out var resolved))
                {
                    Finish(operation, "Rejected", $"No crafting folder exists at '{folderPath}'.");
                    return;
                }

                var folderLists = manager.GetListsForFolderRun(resolved, operation.IncludeSubfolders)
                    .Where(CraftingGatherBridge.HasFolderWork).ToArray();
                if (folderLists.Length == 0)
                {
                    Finish(operation, "Rejected", $"Folder '{resolved}' has no lists with enabled recipes.");
                    return;
                }

                started = CraftingGatherBridge.StartTrackedFolder(operation.Run, CraftingListManager.FormatFolderPath(resolved), folderLists);
            }
            else
            {
                var list = operation.ListId is { } listId
                    ? GatherBuddy.CraftingListManager.GetListByID(listId)
                    : CreateRecipeList(operation.RecipeId!.Value, operation.Quantity);
                if (list == null)
                {
                    Finish(operation, "Rejected", operation.ListId.HasValue
                        ? $"No saved crafting list exists with ID {operation.ListId}."
                        : $"No recipe found with ID {operation.RecipeId}.");
                    return;
                }
                if (list.Recipes.Count == 0)
                {
                    Finish(operation, "Rejected", "Cannot start an empty crafting list.");
                    return;
                }

                started = CraftingGatherBridge.StartTrackedList(operation.Run, list);
            }

            if (!started)
            {
                if (operation.Run.CancelRequested)
                    Finish(operation, "Rejected", "Cancelled before crafting began.", "Cancelled");
                else
                    Finish(operation, "Rejected", "Gather + Craft could not start; another automation may be active or prerequisites are unavailable.");
                return;
            }

            lock (_gate)
            {
                if (_disposed) return;
                operation.Admitted = true;
                operation.State = operation.Run.HasStarted ? "Started" : "Queued";
                if (operation.Run.HasStarted)
                    operation.Message = "Gather + Craft started using the saved list's settings.";
            }
        }
        catch (Exception ex)
        {
            Finish(operation, "Rejected", $"Could not start crafting list: {ex.Message}");
        }
    }

    private static CraftingListDefinition? CreateRecipeList(uint recipeId, int quantity)
    {
        if (quantity <= 0 || RecipeManager.GetRecipe(recipeId) is not { } recipe) return null;
        return new()
        {
            ID = -1,
            Name = $"Command: {recipe.ItemResult.Value.Name.ExtractText()} x{quantity}",
            Recipes = [new(recipeId, quantity)],
        };
    }

    private void Finish(StartOperation operation, string state, string message, string? resultState = null)
    {
        lock (_gate)
        {
            if (_disposed) return;
            operation.State = state;
            operation.Message = message;
            if (state == "Rejected") operation.Run.Finish(resultState ?? state, message);
        }
    }

    private void Prune()
    {
        while (_operations.Count >= MaximumHistory && _order.TryPeek(out var oldest)
            && _operations[oldest].Run.IsTerminal)
        {
            _order.Dequeue();
            _operations.Remove(oldest);
        }
    }

    private static string Serialize<T>(T result) => JsonSerializer.Serialize(result, JsonOptions);
    private static string Error(string code, string message) => Serialize(new { accepted = false, errorCode = code, error = message });

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            _operations.Clear();
            _order.Clear();
        }
    }
}
