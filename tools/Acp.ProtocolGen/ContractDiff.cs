using System.Text.Json;

namespace Acp.ProtocolGen;

internal static class ContractDiff
{
    internal static IEnumerable<string> Compare(string baseline, IReadOnlyDictionary<string, string> current)
    {
        foreach (var (file, content) in current.Where(pair => pair.Key.EndsWith("/manifest.json", StringComparison.Ordinal)))
        {
            using var next = JsonDocument.Parse(content);
            var id = next.RootElement.GetProperty("id").GetString()!;
            var previous = Path.Combine(baseline, file);
            if (!File.Exists(previous))
            {
                yield return $"+ profile {id}";
                continue;
            }

            using var old = JsonDocument.Parse(File.ReadAllBytes(previous));
            foreach (var item in CompareEntries(id, "method", old.RootElement.GetProperty("methods"),
                         next.RootElement.GetProperty("methods"), MethodKey))
                yield return item;

            foreach (var item in CompareEntries(id, "type", old.RootElement.GetProperty("types"),
                         next.RootElement.GetProperty("types"), static e => e.GetProperty("name").GetString()!))
                yield return item;
        }

        foreach (var entry in GeneratedArtifacts.Differences(baseline, current))
        {
            if (entry.EndsWith(".g.cs", StringComparison.Ordinal))
                yield return $"{entry} (.NET source; review public API)";
            else if (entry.StartsWith("- ", StringComparison.Ordinal) && entry.EndsWith("/manifest.json", StringComparison.Ordinal))
                yield return $"- profile {entry[2..^"/manifest.json".Length]}";
        }
    }

    private static string MethodKey(JsonElement method)
    {
        var kind = method.GetProperty("resultType").ValueKind == JsonValueKind.Null ? "notification" : "request";
        return $"{method.GetProperty("lane").GetString()} {method.GetProperty("name").GetString()} ({kind})";
    }

    private static IEnumerable<string> CompareEntries(string id, string category, JsonElement old, JsonElement next,
        Func<JsonElement, string> key)
    {
        var previous = old.EnumerateArray().ToDictionary(key, StringComparer.Ordinal);
        foreach (var entry in next.EnumerateArray())
        {
            var name = key(entry);
            if (!previous.Remove(name, out var replaced))
                yield return $"+ {id} {category} {name}";
            else if (!JsonElement.DeepEquals(replaced, entry))
                yield return $"~ {id} {category} {name}";
        }

        foreach (var name in previous.Keys.Order(StringComparer.Ordinal))
            yield return $"- {id} {category} {name}";
    }
}
