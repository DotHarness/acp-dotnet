using System.Text.Json;
using Acp.ProtocolGen;

if (args is ["sync", .. var syncArgs])
    return await SchemaSyncCommand.RunAsync(syncArgs);

if (args.Length > 0 && args[0] is "validate" or "generate" or "check" or "diff")
    return GenerationCommands.Run(args);

if (args.Length != 5 || args[0] != "inspect")
    return Usage();

string? schemaPath = null;
string? metadataPath = null;
for (var i = 1; i < args.Length; i += 2)
{
    var path = args[i + 1];
    if (string.IsNullOrWhiteSpace(path))
        return Usage();

    switch (args[i])
    {
        case "--schema" when schemaPath is null:
            schemaPath = path;
            break;
        case "--meta" when metadataPath is null:
            metadataPath = path;
            break;
        default:
            return Usage();
    }
}

if (schemaPath is null || metadataPath is null)
    return Usage();

try
{
    var input = SchemaInputReader.Read(schemaPath, metadataPath);
    var json = JsonSerializer.Serialize(input, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
    Console.Out.Write(json + "\n");
    return 0;
}
catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or JsonException)
{
    Console.Error.WriteLine(error.Message);
    return 1;
}

static int Usage()
{
    Console.Error.WriteLine("Usage: Acp.ProtocolGen inspect --schema PATH --meta PATH");
    return 2;
}
