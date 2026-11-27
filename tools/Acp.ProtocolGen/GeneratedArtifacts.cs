using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Acp.ProtocolGen;

internal static class GeneratedArtifacts
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true, NewLine = "\n" };

    internal static IReadOnlyDictionary<string, string> Build(string repository, bool includeCode)
    {
        var output = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var profile in LockedProfiles.Read(repository))
        {
            var ir = ContractIrReader.Read(profile.Schema, profile.Meta);
            if (ir.ProtocolVersion != profile.Version)
                throw new InvalidDataException($"Metadata version does not match profile {profile.Id}.");

            if (!includeCode)
                continue;
            output.Add($"{profile.Id}/Dtos.g.cs", DtoEmitter.Emit(ir, profile.Namespace));
            output.Add($"{profile.Id}/Bindings.g.cs", BindingEmitter.Emit(ir, profile.Namespace));
            output.Add($"{profile.Id}/manifest.json", JsonSerializer.Serialize(new
            {
                profile.Id,
                profile.Release,
                ir.ProtocolVersion,
                types = ir.Types.Values.OrderBy(t => t.Name, StringComparer.Ordinal)
                    .Select(t => new { t.Name, t.References, shape = Shape(t.Schema) }),
                methods = ir.Methods.OrderBy(m => m.Lane, StringComparer.Ordinal)
                    .ThenBy(m => m.Name, StringComparer.Ordinal).ThenBy(m => m.ResultType, StringComparer.Ordinal)
            }, Json) + "\n");
        }

        return output;
    }

    internal static void Write(string destination, IReadOnlyDictionary<string, string> artifacts)
    {
        var sibling = destination + "." + Guid.NewGuid().ToString("n");
        var backup = sibling + ".previous";
        try
        {
            Directory.CreateDirectory(sibling);
            foreach (var (name, content) in artifacts)
            {
                var path = Path.Combine(sibling, name);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, content, new UTF8Encoding(false));
            }

            if (Directory.Exists(destination))
                Directory.Move(destination, backup);
            try
            {
                Directory.Move(sibling, destination);
            }
            catch
            {
                if (Directory.Exists(backup))
                    Directory.Move(backup, destination);
                throw;
            }

            if (Directory.Exists(backup))
                Directory.Delete(backup, recursive: true);
        }
        finally
        {
            if (Directory.Exists(sibling))
                Directory.Delete(sibling, recursive: true);
        }
    }

    internal static IEnumerable<string> Differences(string directory, IReadOnlyDictionary<string, string> current)
    {
        var previous = Directory.Exists(directory)
            ? Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories)
                .ToDictionary(path => Path.GetRelativePath(directory, path).Replace('\\', '/'), StringComparer.Ordinal)
            : new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (name, content) in current)
        {
            if (!previous.Remove(name, out var path))
                yield return $"+ {name}";
            else if (!Encoding.UTF8.GetBytes(content).AsSpan().SequenceEqual(File.ReadAllBytes(path)))
                yield return $"~ {name}";
        }

        foreach (var name in previous.Keys.Order(StringComparer.Ordinal))
            yield return $"- {name}";
    }

    private static string Shape(JsonElement schema)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
            WriteShape(writer, schema);
        return Convert.ToHexStringLower(SHA256.HashData(buffer.ToArray()));
    }

    private static void WriteShape(Utf8JsonWriter writer, JsonElement node)
    {
        switch (node.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var member in node.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal))
                {
                    writer.WritePropertyName(member.Name);
                    WriteShape(writer, member.Value);
                }
                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in node.EnumerateArray())
                    WriteShape(writer, item);
                writer.WriteEndArray();
                break;
            default:
                node.WriteTo(writer);
                break;
        }
    }
}
