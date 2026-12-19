using System;

namespace GatherBuddy.Crafting;

/// <summary>Parses and formats the <c>/vulcan craft-folder</c> and <c>craft-list</c> chat commands.</summary>
internal static class CraftingFolderCommand
{
    public const string IncludeSubfoldersFlag = "--include-subfolders";
    public const string Usage = "/vulcan craft-folder [--include-subfolders] [--] <folder path>";

    /// <summary>Reads leading options, then treats the whole remainder as the folder path so spaces need no quotes.</summary>
    public static bool TryParse(string argument, out string path, out bool includeSubfolders, out string error)
    {
        path = string.Empty;
        includeSubfolders = false;
        error = Usage;
        var rest = argument.Trim();
        while (rest.StartsWith("--", StringComparison.Ordinal))
        {
            var end = rest.IndexOf(' ');
            var token = end < 0 ? rest : rest[..end];
            rest = end < 0 ? string.Empty : rest[end..].TrimStart();
            if (token == "--") break;
            if (!token.Equals(IncludeSubfoldersFlag, StringComparison.OrdinalIgnoreCase))
            {
                error = $"Unknown option '{token}'. {Usage}";
                return false;
            }

            includeSubfolders = true;
        }

        path = rest.Trim();
        return path.Length > 0;
    }

    public static string FormatFolder(string normalizedPath, bool includeSubfolders)
    {
        var flags = includeSubfolders ? IncludeSubfoldersFlag + " " : string.Empty;
        // A path that starts with '-' would read as an option, so end option parsing first.
        if (normalizedPath.StartsWith('-')) flags += "-- ";
        return $"/vulcan craft-folder {flags}{normalizedPath}";
    }

    public static string FormatList(int listId) => $"/vulcan craft-list {listId}";
}
