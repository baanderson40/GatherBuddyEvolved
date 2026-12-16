// Usage: dotnet run --project tools/UldDump -- <sqpack directory> <uld path> [<Dalamud hooks directory>]
//   dotnet run --project tools/UldDump -- "D:\FINAL FANTASY XIV - A Realm Reborn\game\sqpack" ui/uld/GatheringNoteBook.uld
//
// Prints every part set and the widget node tree of the layout. Read the WidgetData section for the stock addon:
// its root node size (the expected size a StockWindowHost checks) and the position and size of each pane.
using System;
using System.IO;
using System.Reflection;
using System.Runtime.Loader;
using Lumina;
using Lumina.Data.Files;

if (args.Length < 2)
{
    Console.Error.WriteLine("Usage: UldDump <sqpack directory> <uld path> [<Dalamud hooks directory>]");
    return 1;
}

var hooks = args.Length > 2
    ? args[2]
    : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "XIVLauncher", "addon", "Hooks", "dev");
AssemblyLoadContext.Default.Resolving += (_, name) =>
{
    var path = Path.Combine(hooks, name.Name + ".dll");
    return File.Exists(path) ? AssemblyLoadContext.Default.LoadFromAssemblyPath(path) : null;
};

using var game = new GameData(args[0]);
if (game.GetFile<UldFile>(args[1]) is not { } layout)
{
    Console.Error.WriteLine($"{args[1]}: not found");
    return 1;
}

Console.WriteLine(args[1]);
for (var i = 0; i < layout.Parts.Length; i++)
{
    var parts = layout.Parts[i].Parts;
    for (var j = 0; j < (parts?.Length ?? 0); j++)
    {
        var part = parts[j];
        var asset = Array.Find(layout.AssetData, entry => entry.Id == part.TextureId);
        Console.WriteLine($"set={i} part={j} {asset.Path.TrimEnd('\0')} {part.U},{part.V} {part.W}x{part.H}");
    }
}

Dump(layout, 0);
return 0;

static void Dump(object value, int depth)
{
    var prefix = new string(' ', depth * 2);
    foreach (var field in value.GetType().GetFields(BindingFlags.Public | BindingFlags.Instance))
    {
        var data = field.GetValue(value);
        if (data is Array array && depth < 4 && data is not byte[])
        {
            if (field.Name is "Parts" or "Timelines")
            {
                continue;
            }

            Console.WriteLine($"{prefix}{field.Name}: [{array.Length}]");
            foreach (var entry in array)
            {
                if (entry != null)
                {
                    Dump(entry, depth + 1);
                }
            }
        }
        else if (data is string text)
        {
            Console.WriteLine($"{prefix}{field.Name}: {text.TrimEnd('\0')}");
        }
        else if (data != null && data.GetType().IsPrimitive || data is Enum)
        {
            Console.WriteLine($"{prefix}{field.Name}: {data}");
        }
        else if (data != null && depth < 4 && data.GetType().Namespace?.StartsWith("Lumina") == true)
        {
            Console.WriteLine($"{prefix}{field.Name}:");
            Dump(data, depth + 1);
        }
    }
}
