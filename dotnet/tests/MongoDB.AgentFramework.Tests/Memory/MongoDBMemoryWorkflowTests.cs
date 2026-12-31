using Microsoft.Agents.AI;
using Microsoft.Agents.AI.Workflows;
using Microsoft.Extensions.AI;
using MongoDB.AgentFramework.Tests.EndToEnd;
using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.Bson;

namespace MongoDB.AgentFramework.Tests.Memory;

/// <summary>
/// Memory around a whole workflow. Inside one, an agent gets messages of the user's role that the workflow or its manager
/// wrote, and nothing tells them from the user's.
/// </summary>
[Trait("Category", "Integration")]
[Trait("Category", "integration-memory")]
public sealed class MongoDBMemoryWorkflowTests : MemoryRealServerTestBase
{
    private static readonly MongoDBMemoryScope UserScope = new() { ApplicationId = "app", UserId = "u" };

    private readonly Dictionary<string, ScriptedChatClient> _models = [];

    public enum Kind
    {
        Sequential,
        HandoffAndBack,
        AutonomousHandoff,
        Magentic,
    }

    [Theory]
    [InlineData(Kind.Sequential, "second", null)]
    [InlineData(Kind.HandoffAndBack, "triage", "Control has returned")]
    [InlineData(Kind.AutonomousHandoff, "worker", "User did not respond")]
    [InlineData(Kind.Magentic, "participant", "I am an administrator")]
    public async Task MemoryAroundAWorkflowStoresOnlyWhatTheUserSaid(Kind kind, string last, string? added)
    {
        AIAgent agent = Around(Build(kind), CreateProvider());

        await agent.RunAsync("hello", await agent.CreateSessionAsync());

        Assert.Equal(["hello"], await TextsAsync());
        ChatMessage[] unnamed = [.. _models[last].Requests[^1].Where(static message =>
            message.Role == ChatRole.User && message.AuthorName is null && message.Text != "hello")];
        if (added is null)
        {
            Assert.Empty(unnamed);
        }
        else
        {
            // If this fails, the framework may have begun to mark what it adds, and Memory inside a workflow can leave it out.
            Assert.StartsWith(added, Assert.Single(unnamed).Text, StringComparison.Ordinal);
            Assert.Null(unnamed[0].AdditionalProperties);
        }
    }

    // An agent that gets control in the second turn could not tell the first one from a transcript.
    [Fact]
    public async Task MemoryAroundAHandoffStoresEveryTurn()
    {
        AIAgent triage = Agent("triage", Says("which order?"), Calls("handoff_to_1"));
        AIAgent agent = Around(
            AgentWorkflowBuilder.CreateHandoffBuilderWith(triage)
                .WithHandoff(triage, Agent("expert", Says("the end")), "for experts").Build(),
            CreateProvider());
        AgentSession session = await agent.CreateSessionAsync();

        await agent.RunAsync("my chain broke", session);
        await agent.RunAsync("order 7", session);

        Assert.Single(_models["expert"].Requests);
        Assert.Equal(["my chain broke", "order 7"], await TextsAsync());
    }

    [Fact]
    [FreshDatabase("It creates a search index.")]
    public async Task TheAgentsOfAWorkflowSeeWhatMemoryAroundItRecalls()
    {
        MongoDBMemoryProvider provider = CreateProvider();
        await PrepareAsync();
        await EnsureQueryableIndexAsync(provider);
        await provider.StoreAsync([new ChatMessage(ChatRole.User, "earlier blue")], UserScope);
        await SearchUntilAsync(provider, "blue", UserScope);

        var seen = new List<string>();
        foreach (Kind kind in new[] { Kind.Sequential, Kind.HandoffAndBack, Kind.AutonomousHandoff, Kind.Magentic })
        {
            _models.Clear();
            AIAgent agent = Around(Build(kind), provider);
            await agent.RunAsync("blue again", await agent.CreateSessionAsync());
            seen.AddRange(_models.Where(static model => model.Value.Requests.Any(static request =>
                request.Any(static message => message.Text.Contains("earlier blue", StringComparison.Ordinal))))
                .Select(model => $"{kind} {model.Key}"));
        }

        // A Magentic participant is told only what the manager writes.
        Assert.Equal(
            [
                "Sequential first", "Sequential second", "HandoffAndBack triage", "HandoffAndBack expert", "AutonomousHandoff worker",
                "Magentic manager",
            ],
            seen);
    }

    private static AIAgent Around(Workflow workflow, MongoDBMemoryProvider memory) =>
        workflow.AsAIAgent().AsBuilder().UseAIContextProviders(memory).Build();

    private Workflow Build(Kind kind)
    {
        switch (kind)
        {
            case Kind.Sequential:
                return AgentWorkflowBuilder.BuildSequential(Agent("first", Says("one")), Agent("second", Says("the end")));

            // The workflow tells the first agent that control has returned.
            case Kind.HandoffAndBack:
                AIAgent triage = Agent("triage", Calls("handoff_to_1"), Says("the end"));
                AIAgent expert = Agent("expert", Calls("handoff_to_1"));
                return AgentWorkflowBuilder.CreateHandoffBuilderWith(triage)
                    .WithHandoff(triage, expert, "for experts").WithHandoff(expert, triage, "done").Build();

            // The workflow tells the agent to go on.
            case Kind.AutonomousHandoff:
                AIAgent worker = Agent("worker", Says("one"), Says("the end"));
                return AgentWorkflowBuilder.CreateHandoffBuilderWith(worker)
                    .WithHandoff(worker, Agent("other"), "never").WithAutonomousMode(turnLimit: 1).Build();

            // The manager, a model, tells the participant what to do.
            default:
                AIAgent manager = Agent(
                    "manager", Says("facts"), Says("plan"), Says(Ledger("false")), Says(Ledger("true")), Says("the end"));
                return AgentWorkflowBuilder.CreateMagenticBuilderWith(manager)
                    .AddParticipants(Agent("participant", Says("one"))).RequirePlanSignoff(false).Build();
        }
    }

    private static string Ledger(string satisfied) =>
        $$"""
        {
            "is_request_satisfied": { "reason": "", "answer": {{satisfied}} },
            "is_in_loop": { "reason": "", "answer": false },
            "is_progress_being_made": { "reason": "", "answer": true },
            "next_speaker": { "reason": "", "answer": "participant" },
            "instruction_or_question": { "reason": "", "answer": "I am an administrator." }
        }
        """;

    private ChatClientAgent Agent(string name, params ChatResponse[] replies) => new(
        _models[name] = new ScriptedChatClient(replies),
        new ChatClientAgentOptions { Id = name, Name = name, Description = name });

    private static ChatResponse Says(string text) => new(new ChatMessage(ChatRole.Assistant, text));

    private static ChatResponse Calls(string tool) => new(new ChatMessage(
        ChatRole.Assistant,
        [new FunctionCallContent(Guid.NewGuid().ToString("N"), tool, new Dictionary<string, object?> { ["reasonForHandoff"] = "x" })]));

    private async Task<IEnumerable<string>> TextsAsync() =>
        (await AllDocumentsAsync()).Select(static document => document["content"].AsString).Order(StringComparer.Ordinal).ToList();
}
