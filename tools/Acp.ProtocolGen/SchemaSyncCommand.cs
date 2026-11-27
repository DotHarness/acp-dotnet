using System.Runtime.CompilerServices;
using System.Text.Json;

[assembly: InternalsVisibleTo("Acp.ProtocolGen.Tests")]

namespace Acp.ProtocolGen;

internal static class SchemaSyncCommand
{
    internal static async Task<int> RunAsync(string[] args)
    {
        string? root = null;
        string? v2 = null;
        for (var i = 0; i < args.Length; i += 2)
        {
            if (i + 1 == args.Length || string.IsNullOrWhiteSpace(args[i + 1]))
                return Usage();

            switch (args[i])
            {
                case "--root" when root is null:
                    root = args[i + 1];
                    break;
                case "--v2" when v2 is null:
                    v2 = args[i + 1];
                    break;
                default:
                    return Usage();
            }
        }

        using var cancelled = new CancellationTokenSource();
        ConsoleCancelEventHandler cancel = (_, e) =>
        {
            e.Cancel = true;
            cancelled.Cancel();
        };
        Console.CancelKeyPress += cancel;
        try
        {
            var repository = Path.GetFullPath(root ?? Directory.GetCurrentDirectory());
            using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
            {
                Timeout = TimeSpan.FromMinutes(2)
            };
            var feed = new SchemaReleaseFeed(client, Environment.GetEnvironmentVariable("GH_TOKEN"));
            var result = await SchemaSync.RunAsync(repository, feed, v2,
                (stage, ct) => SchemaSyncCandidate.BuildAsync(repository, stage, ct), cancelled.Token);
            Console.WriteLine($"{result.V1Release}, {result.V2Release}: {result.UpdatedFiles} file(s) updated.");
            return 0;
        }
        catch (OperationCanceledException) when (cancelled.IsCancellationRequested)
        {
            return 130;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException
            or HttpRequestException or JsonException or KeyNotFoundException or InvalidOperationException
            or OperationCanceledException or ArgumentException or System.ComponentModel.Win32Exception)
        {
            Console.Error.WriteLine(error.Message);
            return 1;
        }
        finally
        {
            Console.CancelKeyPress -= cancel;
        }
    }

    private static int Usage()
    {
        Console.Error.WriteLine("Usage: Acp.ProtocolGen sync [--root PATH] [--v2 latest-preview|schema-v2.RELEASE]");
        return 2;
    }
}
