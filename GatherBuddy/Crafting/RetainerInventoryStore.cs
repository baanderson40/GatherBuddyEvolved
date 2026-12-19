using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace GatherBuddy.Crafting;

internal enum RetainerInventoryLoadStatus
{
    Ok,
    Missing,
    Empty,
    Corrupt,
    NewerVersion,
}

internal sealed record RetainerInventoryLoadResult(
    RetainerInventoryLoadStatus Status,
    ulong OwnerContentId,
    IReadOnlyList<RetainerSnapshot> Snapshots)
{
    public static RetainerInventoryLoadResult None(RetainerInventoryLoadStatus status)
        => new(status, 0, []);
}

// Per-character JSON persistence. Loading never throws and never modifies the file; a missing, empty,
// truncated, garbage or newer-version file is reported and treated as "never scanned". Saving writes a temp
// file then moves it over the target, so an interrupted write leaves the previous file loadable.
internal static class RetainerInventoryStore
{
    public const int CurrentVersion = 1;

    public static string FileName(ulong ownerContentId) => $"RetainerInventory.{ownerContentId}.json";

    private sealed class FileModel
    {
        public int Version { get; set; }
        public ulong OwnerContentId { get; set; }
        public List<RetainerModel>? Retainers { get; set; }
    }

    private sealed class RetainerModel
    {
        public ulong RetainerId { get; set; }
        public DateTime CapturedAtUtc { get; set; }
        public List<ItemModel>? Items { get; set; }
    }

    private sealed class ItemModel
    {
        public uint ItemId { get; set; }
        public int NQ { get; set; }
        public int HQ { get; set; }
    }

    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    public static string Serialize(ulong ownerContentId, IEnumerable<RetainerSnapshot> snapshots)
    {
        var model = new FileModel
        {
            Version = CurrentVersion,
            OwnerContentId = ownerContentId,
            Retainers = snapshots
                .OrderBy(s => s.RetainerId)
                .Select(s => new RetainerModel
                {
                    RetainerId = s.RetainerId,
                    CapturedAtUtc = s.CapturedAtUtc,
                    Items = s.Items
                        .OrderBy(i => i.Key)
                        .Select(i => new ItemModel { ItemId = i.Key, NQ = i.Value.NQ, HQ = i.Value.HQ })
                        .ToList(),
                })
                .ToList(),
        };

        return JsonSerializer.Serialize(model, Options);
    }

    public static RetainerInventoryLoadResult Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return RetainerInventoryLoadResult.None(RetainerInventoryLoadStatus.Empty);

        FileModel? model;
        try
        {
            model = JsonSerializer.Deserialize<FileModel>(json);
        }
        catch (Exception)
        {
            return RetainerInventoryLoadResult.None(RetainerInventoryLoadStatus.Corrupt);
        }

        if (model == null || model.Version <= 0 || model.OwnerContentId == 0)
            return RetainerInventoryLoadResult.None(RetainerInventoryLoadStatus.Corrupt);

        if (model.Version > CurrentVersion)
            return RetainerInventoryLoadResult.None(RetainerInventoryLoadStatus.NewerVersion);

        var snapshots = new List<RetainerSnapshot>();
        foreach (var retainer in model.Retainers ?? [])
        {
            if (retainer.RetainerId == 0)
                continue;

            var items = new Dictionary<uint, RetainerItemCounts>();
            foreach (var item in retainer.Items ?? [])
            {
                if (item.ItemId == 0 || item.NQ < 0 || item.HQ < 0 || item.NQ + item.HQ == 0)
                    continue;

                items[item.ItemId] = new RetainerItemCounts(item.NQ, item.HQ);
            }

            snapshots.Add(new RetainerSnapshot(retainer.RetainerId, retainer.CapturedAtUtc, items));
        }

        return new RetainerInventoryLoadResult(RetainerInventoryLoadStatus.Ok, model.OwnerContentId, snapshots);
    }

    public static RetainerInventoryLoadResult Load(string path)
    {
        try
        {
            if (!File.Exists(path))
                return RetainerInventoryLoadResult.None(RetainerInventoryLoadStatus.Missing);

            return Parse(File.ReadAllText(path));
        }
        catch (Exception)
        {
            return RetainerInventoryLoadResult.None(RetainerInventoryLoadStatus.Corrupt);
        }
    }

    // Returns false when the write failed; the previous file is left as it was. writeTemp is a seam for tests.
    public static bool TrySave(string path, string json, Action<string, string>? writeTemp = null)
    {
        var temp = path + ".tmp";
        try
        {
            var directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory))
                Directory.CreateDirectory(directory);

            (writeTemp ?? File.WriteAllText)(temp, json);
            File.Move(temp, path, overwrite: true);
            return true;
        }
        catch (Exception)
        {
            try
            {
                if (File.Exists(temp))
                    File.Delete(temp);
            }
            catch (Exception)
            {
                // Best effort cleanup only.
            }

            return false;
        }
    }
}
