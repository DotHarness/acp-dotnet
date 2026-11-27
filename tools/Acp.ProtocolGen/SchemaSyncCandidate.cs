using System.Diagnostics;

namespace Acp.ProtocolGen;

internal static class SchemaSyncCandidate
{
    private const string ExperimentalProject = "src/DotHarness.Acp.Experimental/DotHarness.Acp.Experimental.csproj";

    internal static async Task BuildAsync(string repository, string stage, CancellationToken ct)
    {
        foreach (var file in new[] { "Directory.Build.props", "Directory.Build.targets", "Directory.Packages.props", "global.json" })
        {
            var source = Path.Combine(repository, file);
            if (File.Exists(source))
                File.Copy(source, Path.Combine(stage, file));
        }
        foreach (var name in new[] { "DotHarness.Acp", "DotHarness.Acp.Experimental" })
            CopySource(Path.Combine(repository, "src", name), Path.Combine(stage, "src", name));

        var packageSource = Directory.CreateDirectory(Path.Combine(stage, "offline-source")).FullName;
        var command = new ProcessStartInfo
        {
            FileName = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet",
            WorkingDirectory = stage,
            UseShellExecute = false
        };
        command.Environment.Remove("GH_TOKEN");
        command.Environment.Remove("GITHUB_TOKEN");
        foreach (var argument in new[] { "build", ExperimentalProject, "--configuration", "Release", "--nologo",
                     "--source", packageSource, "-m:1", "-nr:false", "-p:NuGetAudit=false", "-p:TreatWarningsAsErrors=true" })
            command.ArgumentList.Add(argument);

        ct.ThrowIfCancellationRequested();
        using var process = Process.Start(command) ?? throw new IOException("Could not start the candidate build.");
        try
        {
            await process.WaitForExitAsync(ct);
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync();
            }
            throw;
        }
        if (process.ExitCode != 0)
            throw new InvalidDataException("The isolated SDK candidate did not compile. No checkout files were replaced.");
    }

    private static void CopySource(string source, string target)
    {
        Directory.CreateDirectory(target);
        foreach (var file in Directory.GetFiles(source))
            File.Copy(file, Path.Combine(target, Path.GetFileName(file)));
        foreach (var folder in Directory.GetDirectories(source))
        {
            var name = Path.GetFileName(folder);
            if (name is not ("obj" or "bin"))
                CopySource(folder, Path.Combine(target, name));
        }
    }
}
