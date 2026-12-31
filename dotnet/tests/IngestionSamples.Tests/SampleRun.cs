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

    // For both runs together. Longer than a sample waits for an index, so that its own message about the index is what is seen.
    private static readonly TimeSpan s_limit = TimeSpan.FromMinutes(7);

    /// <summary>Runs the sample twice, and gives each run's output and what the chat model was sent to <paramref name="check"/>, and the
    /// texts that were embedded to <paramref name="checkEmbedded"/>.</summary>
    public static async Task TwiceAsync(
        string sample,
        Func<ModelRequest, ModelReply> script,
        Action<string, IReadOnlyList<ModelRequest>> check,
        Action<IReadOnlyList<string>>? checkEmbedded = null)
    {
        await AtlasLocalFixture.EnsureStartedAsync();
        string database = MongoTestEnvironment.CreateDatabaseName(sample);
        using var limit = new CancellationTokenSource(s_limit);
        try
        {
            for (int run = 1; run <= 2; run++)
            {
                using var model = new ModelStandIn(script);
                (int exitCode, string output) = await StartAsync(sample, database, model.Endpoint, limit.Token);
                Assert.True(exitCode == 0, $"Run {run} of {sample} ended with {exitCode}:\n{output}");
                check(output, [.. model.Requests]);
                checkEmbedded?.Invoke([.. model.Embedded]);
            }
        }
        finally
        {
            try
            {
                using var client = new MongoClient(MongoTestEnvironment.Uri);
                await client.DropDatabaseAsync(database);
            }
            catch (Exception exception) when (exception is MongoException or TimeoutException)
            {
                // Thrown from here, it would hide why the sample failed.
                Console.Error.WriteLine($"{database} was not dropped: {exception.Message}");
            }
        }
    }

    private static async Task<(int ExitCode, string Output)> StartAsync(string sample, string database, string modelEndpoint, CancellationToken limit)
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
        try
        {
            await process.WaitForExitAsync(limit);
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
