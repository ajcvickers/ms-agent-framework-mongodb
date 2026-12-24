using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Agents.AI.Workflows;

namespace CustomerSupport;

public sealed record RefundToAssess(string RefundId, string OrderNumber, decimal Amount, string Reason);

public sealed record ApprovalNeeded(string RefundId, string OrderNumber, decimal Amount, string Reason);

public sealed record RefundDecision(string RefundId, bool Approved, string DecidedBy);

/// <summary>
/// Refunds up to <see cref="AutomaticLimit"/> are paid at once. Larger ones pause until a manager decides, which can be days
/// later and in another process: the paused workflow lives in the store's checkpoints, not in memory.
/// </summary>
public sealed class RefundService(ISupportStore store, TimeProvider? clock = null)
{
    public const decimal AutomaticLimit = 75m;
    public static readonly TimeSpan RefundWindow = TimeSpan.FromDays(60);

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly CheckpointManager _checkpoints = CheckpointManager.CreateJson(
        store.RefundCheckpoints,
        new JsonSerializerOptions { TypeInfoResolver = new DefaultJsonTypeInfoResolver() });

    public async Task<RefundResult> RequestAsync(
        string customerId, string orderNumber, string reason, CancellationToken cancellationToken = default)
    {
        Order? order = await store.GetOrderAsync(customerId, orderNumber, cancellationToken).ConfigureAwait(false);
        if (order is null)
        {
            return new(null, "There is no such order on this account.");
        }

        if (_clock.GetUtcNow() - order.PlacedAt > RefundWindow)
        {
            return new(null, $"Order {order.Number} is outside the {RefundWindow.TotalDays:0}-day refund window.");
        }

        var refund = new Refund(
            Guid.NewGuid().ToString("N"), customerId, order.Number, order.Total, reason, RefundStatus.Requested, _clock.GetUtcNow());
        if (!await store.TryAddRefundAsync(refund, cancellationToken).ConfigureAwait(false))
        {
            return new(null, $"Order {order.Number} already has a refund.");
        }

        await StartAsync(refund, cancellationToken).ConfigureAwait(false);
        return await DescribeAsync(refund.Id, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Resumes the paused workflow with a manager's decision.</summary>
    public async Task<RefundResult> DecideAsync(
        string refundId, bool approved, string manager, CancellationToken cancellationToken = default)
    {
        Refund refund = await store.GetRefundAsync(refundId, cancellationToken).ConfigureAwait(false)
            ?? throw new ArgumentException($"There is no refund '{refundId}'.", nameof(refundId));
        if (refund is not { Status: RefundStatus.AwaitingApproval, WorkflowSessionId: { } sessionId, CheckpointId: { } checkpointId })
        {
            return Describe(refund);
        }

        await using Run run = await InProcessExecution
            .ResumeAsync(BuildWorkflow(), new CheckpointInfo(sessionId, checkpointId), _checkpoints, cancellationToken)
            .ConfigureAwait(false);
        ExternalRequest request = run.OutgoingEvents.OfType<RequestInfoEvent>().Single().Request;
        await run.ResumeAsync([request.CreateResponse(new RefundDecision(refundId, approved, manager))], cancellationToken)
            .ConfigureAwait(false);
        ThrowIfFailed(run);
        return await DescribeAsync(refundId, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Restarts refunds whose process stopped before the workflow paused or finished. Run once at startup.</summary>
    public async Task RecoverAsync(CancellationToken cancellationToken = default)
    {
        foreach (Refund refund in await store.GetRefundsAsync(RefundStatus.Requested, cancellationToken).ConfigureAwait(false))
        {
            await StartAsync(refund, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task StartAsync(Refund refund, CancellationToken cancellationToken)
    {
        await using Run run = await InProcessExecution
            .RunAsync(
                BuildWorkflow(),
                new RefundToAssess(refund.Id, refund.OrderNumber, refund.Amount, refund.Reason),
                _checkpoints,
                sessionId: Guid.NewGuid().ToString("N"),
                cancellationToken)
            .ConfigureAwait(false);
        ThrowIfFailed(run);
        if (await run.GetStatusAsync(cancellationToken).ConfigureAwait(false) == RunStatus.PendingRequests)
        {
            CheckpointInfo paused = run.OutgoingEvents
                .OfType<SuperStepCompletedEvent>()
                .Select(static step => step.CompletionInfo?.Checkpoint)
                .Last(static checkpoint => checkpoint is not null)!;
            await store.PauseRefundAsync(refund.Id, paused.SessionId, paused.CheckpointId, cancellationToken).ConfigureAwait(false);
        }
    }

    private Workflow BuildWorkflow()
    {
        var assess = new AssessExecutor();
        RequestPort approval = RequestPort.Create<ApprovalNeeded, RefundDecision>(AssessExecutor.ApprovalPort);
        var pay = new PayExecutor(store);
        return new WorkflowBuilder(assess)
            .AddEdge(assess, approval)
            .AddEdge(assess, pay)
            .AddEdge(approval, pay)
            .WithOutputFrom(pay)
            .Build();
    }

    private async Task<RefundResult> DescribeAsync(string refundId, CancellationToken cancellationToken) =>
        Describe((await store.GetRefundAsync(refundId, cancellationToken).ConfigureAwait(false))!);

    private static RefundResult Describe(Refund refund) => new(refund, refund.Status switch
    {
        RefundStatus.Refunded => $"{refund.Amount:0.00} for order {refund.OrderNumber} has been refunded.",
        RefundStatus.Rejected => $"The refund for order {refund.OrderNumber} was declined.",
        RefundStatus.AwaitingApproval => $"The refund for order {refund.OrderNumber} is waiting for a manager to approve it.",
        _ => $"The refund for order {refund.OrderNumber} is being processed.",
    });

    // A workflow reports a failed step as an event, so without this a refund could stop silently.
    private static void ThrowIfFailed(Run run)
    {
        if (run.OutgoingEvents.OfType<WorkflowErrorEvent>().FirstOrDefault() is { } error)
        {
            throw new InvalidOperationException("The refund workflow failed.", error.Exception);
        }
    }
}

public sealed record RefundResult(Refund? Refund, string Message);

[SendsMessage(typeof(ApprovalNeeded))]
[SendsMessage(typeof(RefundDecision))]
internal sealed class AssessExecutor() : Executor<RefundToAssess>("assess")
{
    public const string ApprovalPort = "manager-approval";

    public override ValueTask HandleAsync(
        RefundToAssess message, IWorkflowContext context, CancellationToken cancellationToken = default) =>
        message.Amount <= RefundService.AutomaticLimit
            ? context.SendMessageAsync(
                new RefundDecision(message.RefundId, Approved: true, "automatic"), PayExecutor.ExecutorId, cancellationToken)
            : context.SendMessageAsync(
                new ApprovalNeeded(message.RefundId, message.OrderNumber, message.Amount, message.Reason), ApprovalPort, cancellationToken);
}

[YieldsOutput(typeof(RefundDecision))]
internal sealed class PayExecutor(ISupportStore store) : Executor<RefundDecision>(ExecutorId)
{
    public const string ExecutorId = "pay";

    public override async ValueTask HandleAsync(
        RefundDecision message, IWorkflowContext context, CancellationToken cancellationToken = default)
    {
        // A real app would call its payment service here, with the refund id as the idempotency key.
        await store.TryDecideRefundAsync(message.RefundId, message.Approved, message.DecidedBy, cancellationToken).ConfigureAwait(false);
        await context.YieldOutputAsync(message, cancellationToken).ConfigureAwait(false);
    }
}
