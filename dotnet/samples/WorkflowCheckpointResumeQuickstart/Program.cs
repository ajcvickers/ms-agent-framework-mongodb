using System.Globalization;
using Microsoft.Agents.AI.Workflows;
using MongoDB.AgentFramework;

// Workflow Checkpoint Store: a workflow waits for a manager's approval, its process ends, and another one resumes it.

var store = new MongoDBCheckpointStore(SampleSettings.Database(), new MongoDBCheckpointStoreOptions
{
    CollectionName = "checkpoint_quickstart",
    WorkflowId = "expense-approval",
    Retention = TimeSpan.FromDays(60),
});
await store.EnsureIndexesAsync();   // Once, at deployment.

// Only this user's view reaches these checkpoints. In an application, the user comes from the authenticated caller.
MongoDBCheckpointStore mine = store.ForUser("user-123");
CheckpointManager checkpoints = CheckpointManager.CreateJson(mine);
string sessionId = $"expense-{Guid.NewGuid():N}";

// The run stops at the request port. A checkpoint is saved after each step, so nothing is lost when the process ends here.
await using (Run run = await InProcessExecution.RunAsync(BuildWorkflow(), new Expense("Conference", 480m), checkpoints, sessionId))
{
    ThrowIfFailed(run);
    ApprovalNeeded waiting = PendingRequest(run).Data.As<ApprovalNeeded>()!;
    Console.WriteLine($"Waiting for approval of {Format(waiting.Amount)} for '{waiting.Purpose}'.");
}

// As in another process, days later: the session id is all that is needed. The checkpoints are listed in the order in which
// they were saved.
List<CheckpointInfo> saved = [.. await mine.RetrieveIndexAsync(sessionId)];
Console.WriteLine($"Found {saved.Count} checkpoint(s). Resuming from the latest.");
await using (Run run = await InProcessExecution.ResumeAsync(BuildWorkflow(), saved[^1], checkpoints))
{
    await run.ResumeAsync([PendingRequest(run).CreateResponse(new Decision(Approved: true, "manager-7"))]);
    ThrowIfFailed(run);
    Console.WriteLine($"Result: {run.OutgoingEvents.OfType<WorkflowOutputEvent>().Last().As<string>()}");
}

// Each checkpoint knows the one that it followed, so the history of a run can be told apart from that of another resume.
Console.WriteLine($"{(await mine.RetrieveIndexAsync(sessionId, withParent: saved[^1])).Count()} checkpoint(s) followed the one it resumed from.");

// The run is over, so its checkpoints are of no more use.
Console.WriteLine($"Deleted {await mine.DeleteCheckpointsAsync(sessionId)} checkpoints.");

static Workflow BuildWorkflow()
{
    var request = new RequestApproval();
    RequestPort approval = RequestPort.Create<ApprovalNeeded, Decision>(RequestApproval.Port);
    var pay = new Pay();
    return new WorkflowBuilder(request)
        .AddEdge(request, approval)
        .AddEdge(approval, pay)
        .WithOutputFrom(pay)
        .Build();
}

static ExternalRequest PendingRequest(Run run) => run.OutgoingEvents.OfType<RequestInfoEvent>().Single().Request;

// A step that fails is reported as an event, not as an exception.
static void ThrowIfFailed(Run run)
{
    if (run.OutgoingEvents.OfType<WorkflowErrorEvent>().FirstOrDefault() is { } error)
    {
        throw new InvalidOperationException("The workflow failed.", error.Exception);
    }
}

static string Format(decimal amount) => amount.ToString("0.00", CultureInfo.InvariantCulture);

internal sealed record Expense(string Purpose, decimal Amount);

internal sealed record ApprovalNeeded(string Purpose, decimal Amount);

internal sealed record Decision(bool Approved, string By);

[SendsMessage(typeof(ApprovalNeeded))]
internal sealed class RequestApproval() : Executor<Expense>("request-approval")
{
    public const string Port = "manager-approval";
    public const string AmountKey = "amount";

    public override async ValueTask HandleAsync(Expense message, IWorkflowContext context, CancellationToken cancellationToken = default)
    {
        // Workflow state is part of the checkpoint: the paying step reads the amount from it after the resume.
        await context.QueueStateUpdateAsync(AmountKey, message.Amount, scopeName: "expense", cancellationToken);
        await context.SendMessageAsync(new ApprovalNeeded(message.Purpose, message.Amount), Port, cancellationToken);
    }
}

[YieldsOutput(typeof(string))]
internal sealed class Pay() : Executor<Decision>("pay")
{
    public override async ValueTask HandleAsync(Decision message, IWorkflowContext context, CancellationToken cancellationToken = default)
    {
        decimal amount = await context.ReadStateAsync<decimal>(RequestApproval.AmountKey, scopeName: "expense", cancellationToken);
        string total = amount.ToString("0.00", CultureInfo.InvariantCulture);
        await context.YieldOutputAsync(
            message.Approved ? $"{total} paid, approved by {message.By}" : $"{total} refused by {message.By}", cancellationToken);
    }
}
