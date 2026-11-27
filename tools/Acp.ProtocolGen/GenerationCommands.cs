using System.Text.Json;

namespace Acp.ProtocolGen;

internal static class GenerationCommands
{
    internal static int Run(string[] args)
    {
        var command = args[0];
        string? root = null;
        string? baseline = null;
        for (var i = 1; i < args.Length; i += 2)
        {
            if (i + 1 == args.Length)
                return Usage();
            switch (args[i])
            {
                case "--root" when root is null:
                    root = args[i + 1];
                    break;
                case "--against" when baseline is null && command == "diff":
                    baseline = args[i + 1];
                    break;
                default:
                    return Usage();
            }
        }

        if (command == "diff" && baseline is null)
            return Usage();

        try
        {
            var repository = Path.GetFullPath(root ?? Directory.GetCurrentDirectory());
            var outDir = Path.Combine(repository, "generated");
            var artifacts = GeneratedArtifacts.Build(repository, includeCode: command != "validate");
            switch (command)
            {
                case "validate":
                    Console.WriteLine("Validated all four protocol profiles.");
                    return 0;
                case "generate":
                    GeneratedArtifacts.Write(outDir, artifacts);
                    Console.WriteLine($"Wrote {artifacts.Count} generated files.");
                    return 0;
                case "check":
                    var drift = GeneratedArtifacts.Differences(outDir, artifacts).ToArray();
                    foreach (var line in drift)
                        Console.Error.WriteLine(line);
                    return drift.Length == 0 ? 0 : 1;
                case "diff":
                    if (!Directory.Exists(baseline))
                        throw new InvalidDataException("The baseline generated directory does not exist.");
                    foreach (var line in ContractDiff.Compare(Path.GetFullPath(baseline), artifacts))
                        Console.WriteLine(line);
                    return 0;
                default:
                    return Usage();
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException
            or InvalidDataException or JsonException or KeyNotFoundException or InvalidOperationException)
        {
            Console.Error.WriteLine(error.Message);
            return 1;
        }
    }

    private static int Usage()
    {
        Console.Error.WriteLine("Usage: Acp.ProtocolGen validate|generate|check [--root PATH], or diff --against GENERATED_DIR [--root PATH].");
        return 2;
    }
}
