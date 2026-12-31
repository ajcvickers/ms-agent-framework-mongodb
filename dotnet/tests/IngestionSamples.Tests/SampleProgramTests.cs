namespace MongoDB.AgentFramework.Samples.Ingestion.Tests;

// Each sample is a class of its own, because xUnit runs classes at the same time and the tests of one class in turn.

[Trait("Category", "Integration")]
public sealed class HistoryQuickstartTests
{
    [Fact]
    public Task A_new_agent_continues_the_conversation() => SampleRun.TwiceAsync(
        "HistoryQuickstart",
        static request => request.Last.Text.Contains("Which order") && request.AllText.Contains("SW-1042")
            ? "You asked about SW-1042."
            : "Noted.",
        static (output, requests) =>
        {
            Assert.Contains("Agent: You asked about SW-1042.", output);
            Assert.Contains("Stored 4 messages", output);
            // The first run's conversation is not in the second's.
            Assert.DoesNotContain("Which order", requests[0].AllText);
        });
}

[Trait("Category", "Integration")]
public sealed class SessionPersistenceQuickstartTests
{
    [Fact]
    public Task A_saved_session_is_continued_and_a_stale_write_is_refused() => SampleRun.TwiceAsync(
        "SessionPersistenceQuickstart",
        static request => request.Last.Text.Contains("Which order") && request.AllText.Contains("SW-1042")
            ? "You asked about SW-1042."
            : "Noted.",
        static (output, _) =>
        {
            Assert.Contains("Agent: You asked about SW-1042.", output);
            Assert.Contains("The older copy was refused", output);
            Assert.Contains("Another user finds a session: False", output);
            Assert.Contains("user-123 has 1 session", output);
            Assert.Contains("Deleted: True", output);
        });
}

[Trait("Category", "Integration")]
public sealed class WorkflowCheckpointResumeQuickstartTests
{
    [Fact]
    public Task A_paused_workflow_resumes_from_its_latest_checkpoint() => SampleRun.TwiceAsync(
        "WorkflowCheckpointResumeQuickstart",
        static _ => throw new InvalidOperationException("This sample has no model."),
        static (output, _) =>
        {
            Assert.Contains("Waiting for approval of 480.00", output);
            Assert.Contains("Result: 480.00 paid, approved by manager-7", output);
            Assert.Matches("[1-9][0-9]* checkpoint\\(s\\) followed the one it resumed from", output);
            Assert.Matches("Deleted [1-9][0-9]* checkpoints", output);
        });
}

[Trait("Category", "Integration")]
public sealed class OnDemandRetrievalToolTests
{
    [Fact]
    public Task The_model_searches_only_its_users_tenant() => SampleRun.TwiceAsync(
        "OnDemandRetrievalTool",
        static request => request.Last.Role switch
        {
            "tool" => $"Read: {request.Last.Text}",
            _ when request.Last.Text.Contains("return") =>
                ModelReply.Call(Assert.Single(request.Tools), new { userQuestion = "How long do I have to return a helmet?" }),
            _ => "Hello!",
        },
        static (output, requests) =>
        {
            Assert.Contains("The model searched for: How long do I have to return a helmet?", output);
            Assert.Contains("within 30 days", output);
            Assert.DoesNotContain("within 90 days", string.Concat(requests.Select(static request => request.AllText)));
            // A greeting needs no search: one request for it, two for the question.
            Assert.Equal(3, requests.Count);
        });
}

[Trait("Category", "Integration")]
public sealed class WorkflowRetrievalTests
{
    [Fact]
    public Task The_answering_step_is_given_what_the_first_step_found() => SampleRun.TwiceAsync(
        "WorkflowRetrieval",
        static request => request.AllText.Contains("[Returns policy]") ? "30 days [Returns policy]." : "I do not know.",
        static (output, requests) =>
        {
            Assert.Contains("30 days [Returns policy].", output);
            Assert.Contains("within 30 days", Assert.Single(requests).AllText);
        });
}

[Trait("Category", "Integration")]
public sealed class StructuredMetadataRetrievalTests
{
    [Fact]
    public Task A_plan_of_the_model_becomes_a_filter() => SampleRun.TwiceAsync(
        "StructuredMetadataRetrieval",
        // "repair" is in none of the texts, and a price need not be a whole number.
        static _ => """{"query":"brake repair","category":"Repair","maxPrice":49.99}""",
        static (output, requests) =>
        {
            Assert.Contains("Brake adjustment", output);
            // The category and the price each leave one out.
            Assert.DoesNotContain("Brake pads", output);
            Assert.DoesNotContain("Brake overhaul", output);
            // Not published, though the plan would have it.
            Assert.DoesNotContain("Brake conversion", output);
            Assert.Contains("json_schema", Assert.Single(requests).Json);
        });

    [Theory]
    [InlineData("""{"query":"","category":"Repair","maxPrice":50}""")]   // No words to search for.
    [InlineData("""{"query":"brakes","category":"Service","maxPrice":50}""")]   // Not a category.
    [InlineData("You could ask a mechanic.")]
    public Task A_plan_that_cannot_be_used_does_not_end_the_program(string plan) => SampleRun.TwiceAsync(
        "StructuredMetadataRetrieval",
        _ => plan,
        static (output, _) => Assert.Contains("Brake adjustment", output));
}

[Trait("Category", "Integration")]
public sealed class MongoDBDocumentLoaderTests
{
    [Fact]
    public Task Every_published_article_of_the_tenant_is_read_across_pages() => SampleRun.TwiceAsync(
        "MongoDBDocumentLoader",
        static _ => throw new InvalidOperationException("This sample has no model."),
        static (output, _) =>
        {
            Assert.Contains("article-01: Article 1", output);
            Assert.Contains("article-25: Article 25", output);
            Assert.DoesNotContain("Draft", output);
            Assert.DoesNotContain("wheelhouse", output);
            Assert.Contains("Loaded 25 documents", output);
            Assert.Contains("Stopped after 12", output);
        });
}

[Trait("Category", "Integration")]
public sealed class MemoryQuickstartTests
{
    [Fact]
    public Task A_later_conversation_knows_what_the_user_said_in_an_earlier_one() => SampleRun.TwiceAsync(
        "MemoryQuickstart",
        static request => request.AllText.Contains("I like blue") && request.AllText.Contains("Which helmet") ? "The blue one." : "Noted.",
        static (output, _) =>
        {
            Assert.Contains("Agent: The blue one.", output);
            Assert.Matches(@"Remembered \(\d\.\d\d\): I like blue", output);
        });
}

[Trait("Category", "Integration")]
public sealed class RAGQuickstartTests
{
    [Fact]
    public Task The_answer_comes_from_the_passages() => SampleRun.TwiceAsync(
        "RAGQuickstart",
        static request => request.AllText.Contains("within 30 days") ? "30 days." : "I do not know.",
        static (output, _) =>
        {
            Assert.Contains("Agent: 30 days.", output);
            Assert.Matches(@"Read \(\d\.\d\d\): Returns policy", output);
        });
}

[Trait("Category", "Integration")]
public sealed class MemoryAndRAGTests
{
    [Fact]
    public Task The_model_is_given_both_what_the_user_said_and_what_the_shop_says() => SampleRun.TwiceAsync(
        "MemoryAndRAG",
        static request => request.AllText.Contains("what size was it")
            && request.AllText.Contains("my helmet is a size M") && request.AllText.Contains("within 30 days")
            ? "Your size M can go back within 30 days."
            : "Noted.",
        static (output, _) =>
        {
            Assert.Contains("Agent: Your size M can go back within 30 days.", output);
            Assert.Contains("Remembered: ", output);
            Assert.Contains("Read: Returns policy", output);
        });
}

[Trait("Category", "Integration")]
public sealed class IncrementalIngestionQuickstartTests
{
    [Fact]
    public Task Only_what_changed_is_embedded_again() => SampleRun.TwiceAsync(
        "IncrementalIngestionQuickstart",
        static _ => throw new InvalidOperationException("This sample has no chat model."),
        static (output, _) =>
        {
            Assert.Matches("First load: [1-9][0-9]* stored, 0 unchanged, 0 deleted", output);
            Assert.Matches("Same documents: 0 stored, [1-9][0-9]* unchanged, 0 deleted", output);
            Assert.Matches("Returns policy changed: [1-9][0-9]* stored, [0-9]+ unchanged, [1-9][0-9]* deleted", output);
            Assert.Contains("Removed: delivery", output);
            Assert.Contains("Found: Unused items can be returned within 60 days.", output);
        },
        // It was in the first two loads, and did not change.
        static embedded => Assert.Single(embedded, static text => text.Contains("Orders placed before noon")));
}

[Trait("Category", "Integration")]
public sealed class ParentDocumentRAGQuickstartTests
{
    [Fact]
    public Task The_model_reads_the_whole_document_of_a_chunk_that_matched() => SampleRun.TwiceAsync(
        "ParentDocumentRAGQuickstart",
        // The rule and its exception are in different chunks.
        static request => request.AllText.Contains("Worn brake pads are replaced") && request.AllText.Contains("except on race bikes")
            ? "No, not on race bikes."
            : "I do not know.",
        static (output, _) =>
        {
            Assert.Contains("Agent: No, not on race bikes.", output);
            Assert.Contains("Matched a chunk of", output);
        });
}
