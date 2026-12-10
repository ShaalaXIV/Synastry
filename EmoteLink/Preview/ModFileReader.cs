using System.Text.Json;

namespace EmoteLink.Preview;

/// <summary>
/// The files a mod replaces with given options, read from its own folder: game path to the file on
/// disk, or to another game path for a swap. Covers default_mod.json and group files, and mods kept
/// whole in meta.json. Single and Multi groups only; IMC groups replace no files and Combining
/// groups are left out. Safe off the framework thread.
/// </summary>
internal static class ModFileReader
{
    private static readonly JsonDocumentOptions Lenient = new()
    {
        AllowTrailingCommas = true,
        CommentHandling = JsonCommentHandling.Skip
    };

    public static Dictionary<string, string> Read(string modFolder, IReadOnlyDictionary<string, List<string>> selections)
    {
        var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!Directory.Exists(modFolder)) return files;

        var meta = Path.Combine(modFolder, "meta.json");
        if (File.Exists(meta))
        {
            using var document = Parse(meta);
            if (document is not null)
            {
                if (document.RootElement.TryGetProperty("DefaultData", out var defaults)) AddFiles(modFolder, defaults, files);
                if (document.RootElement.TryGetProperty("Groups", out var groups) && groups.ValueKind == JsonValueKind.Array)
                    foreach (var group in groups.EnumerateArray()) AddGroup(modFolder, group, selections, files);
            }
        }

        var defaultMod = Path.Combine(modFolder, "default_mod.json");
        if (File.Exists(defaultMod))
        {
            using var document = Parse(defaultMod);
            if (document is not null) AddFiles(modFolder, document.RootElement, files);
        }

        foreach (var path in Directory.EnumerateFiles(modFolder, "group_*.json").Order(StringComparer.OrdinalIgnoreCase))
        {
            using var document = Parse(path);
            if (document is not null) AddGroup(modFolder, document.RootElement, selections, files);
        }
        return files;
    }

    private static void AddGroup(string modFolder, JsonElement group, IReadOnlyDictionary<string, List<string>> selections,
        Dictionary<string, string> files)
    {
        if (group.ValueKind != JsonValueKind.Object ||
            !group.TryGetProperty("Options", out var options) || options.ValueKind != JsonValueKind.Array) return;
        var name = group.TryGetProperty("Name", out var nameElement) ? nameElement.GetString() ?? "" : "";
        var type = group.TryGetProperty("Type", out var typeElement) ? typeElement.GetString() ?? "Single" : "Single";
        var multi = type.Equals("Multi", StringComparison.OrdinalIgnoreCase);
        if (!multi && !type.Equals("Single", StringComparison.OrdinalIgnoreCase)) return;

        var list = options.EnumerateArray().ToList();
        selections.TryGetValue(name, out var chosen);
        var defaults = group.TryGetProperty("DefaultSettings", out var defaultElement) &&
                       defaultElement.ValueKind == JsonValueKind.Number && defaultElement.TryGetUInt64(out var value)
            ? value
            : 0UL;
        for (var index = 0; index < list.Count; index++)
        {
            var optionName = list[index].TryGetProperty("Name", out var optionNameElement) ? optionNameElement.GetString() ?? "" : "";
            var on = chosen is not null
                ? chosen.Any(selected => selected.Equals(optionName, StringComparison.OrdinalIgnoreCase))
                : multi ? index < 64 && (defaults & (1UL << index)) != 0 : (ulong)index == defaults;
            if (!on) continue;
            AddFiles(modFolder, list[index], files);
            if (!multi) break;
        }
    }

    private static void AddFiles(string modFolder, JsonElement owner, Dictionary<string, string> files)
    {
        if (owner.ValueKind != JsonValueKind.Object) return;
        if (owner.TryGetProperty("Files", out var replaced) && replaced.ValueKind == JsonValueKind.Object)
            foreach (var file in replaced.EnumerateObject())
            {
                if (file.Value.GetString() is not { Length: > 0 } relative) continue;
                var full = Path.GetFullPath(Path.Combine(modFolder, relative.Replace('/', Path.DirectorySeparatorChar)));
                // A file the mod lists but doesn't have is skipped, as Penumbra skips it.
                if (File.Exists(full)) files[file.Name] = full;
            }
        if (owner.TryGetProperty("FileSwaps", out var swaps) && swaps.ValueKind == JsonValueKind.Object)
            foreach (var swap in swaps.EnumerateObject())
                if (swap.Value.GetString() is { Length: > 0 } target)
                    files[swap.Name] = target;
    }

    private static JsonDocument? Parse(string path)
    {
        try { return JsonDocument.Parse(File.ReadAllBytes(path), Lenient); }
        catch (Exception exception) when (exception is JsonException or IOException or UnauthorizedAccessException) { return null; }
    }
}
