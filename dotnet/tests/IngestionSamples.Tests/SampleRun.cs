using System.Diagnostics;
using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.Driver;

namespace MongoDB.AgentFramework.Samples.Ingestion.Tests;

/// <summary>
/// Runs a sample program as a user does, in a process of its own: on a database that does not exist yet, and then again on
/// what the first run left.
/// </summary>
internal static class SampleRun
{
    /// <summary>The length of the embeddings of <see cref="ModelStandIn"/>.</summary>
    public const int Dimensions = 256;

    private static readonly TimeSpan s_limit = TimeSpan.FromMinutes(2);

    /// <summary>Runs the sample twice, and gives each run's output and what the chat model was sent to <paramref name="check"/>.</summary>
    public static async Task TwiceAsync(
        string sample, Func<ModelRequest, ModelReply> script, Action<string, IReadOnlyList<ModelRequest>> check)
    {
        await AtlasLocalFixture.EnsureStartedAsync();
        string database = MongoTestEnvironment.CreateDatabaseName(sample);
        try
        {
            for (int run = 1; run <= 2; run++)
            {
                using var model = new ModelStandIn(script);
                (int exitCode, string output) = await StartAsync(sample, database, model.Endpoint);
                Assert.True(exitCode == 0, $"Run {run} of {sample} ended with {exitCode}:\n{output}");
                check(output, [.. model.Requests]);
            }
        }
        finally
        {
            using var client = new MongoClient(MongoTestEnvironment.Uri);
            await client.DropDatabaseAsync(database);
        }
    }

    private static async Task<(int ExitCode, string Output)> StartAsync(string sample, string database, string modelEndpoint)
    {
        var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet", [PathOf(sample)])
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.Environment["MONGODB_URI"] = MongoTestEnvironment.Uri;
        start.Environment["MONGODB_DATABASE"] = database;
        start.Environment["OPENAI_BASE_URL"] = modelEndpoint;
        start.Environment["OPENAI_API_KEY"] = "none";
        start.Environment["OPENAI_CHAT_MODEL"] = "stand-in";
        start.Environment["OPENAI_EMBEDDING_MODEL"] = "stand-in";
        start.Environment["OPENAI_EMBEDDING_DIMENSIONS"] = $"{Dimensions}";

        using Process process = Process.Start(start)!;
        Task<string> output = process.StandardOutput.ReadToEndAsync();
        Task<string> errors = process.StandardError.ReadToEndAsync();
        using var limit = new CancellationTokenSource(s_limit);
        try
        {
            await process.WaitForExitAsync(limit.Token);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException($"{sample} did not end within {s_limit}:\n{await output}\n{await errors}");
        }

        return (process.ExitCode, await output + await errors);
    }

    // The build of this project builds the samples too, in the same configuration.
    private static string PathOf(string sample)
    {
        var tests = new DirectoryInfo(AppContext.BaseDirectory);   // tests/IngestionSamples.Tests/bin/<configuration>/<framework>
        string configuration = tests.Parent!.Name;
        string root = tests.Parent.Parent!.Parent!.Parent!.Parent!.FullName;
        return Path.Combine(root, "samples", sample, "bin", configuration, "net10.0", $"{sample}.dll");
    }
}
