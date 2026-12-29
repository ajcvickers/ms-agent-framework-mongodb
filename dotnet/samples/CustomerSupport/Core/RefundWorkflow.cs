using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Agents.AI.Workflows;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using MongoDB.AgentFramework;

namespace CustomerSupport;

public sealed record RefundToAssess(string RefundId, string OrderNumber, decimal Amount, string Reason);

public sealed record ApprovalNeeded(string RefundId, string OrderNumber, decimal Amount, string Reason);

public sealed record RefundDecision(string RefundId, bool Approved, string DecidedBy);

/// <summary>
/// Refunds up to <see cref="AutomaticLimit"/> are paid at once. Larger ones pause until a manager decides, which can be days
/// later and in another process: the paused workflow lives in the database, not in memory.
/// </summary>
/// <param name="shop">Where orders and refunds are kept.</param>
/// <param name="checkpoints">Where paused workflows are kept.</param>
/// <param name="clock">What time it is.</param>
/// <param name="pay">
/// Calls the payment service. It can run more than once for a refund, so it must use the refund's id as its idempotency key.
/// Nothing is paid without it: this is a demo.
/// </param>
/// <param name="logger">Where failures go that the customer is not told about.</param>
public sealed class RefundService(
    Shop shop,
    MongoDBCheckpointStore checkpoints,
    TimeProvider? clock = null,
    Func<Refund, CancellationToken, Task>? pay = null,
    ILogger<RefundService>? logger = null)
{
    public const decimal AutomaticLimit = 75m;
    public static readonly TimeSpan RefundWindow = TimeSpan.FromDays(60);

    // Longer than a refund takes, so one that is being processed right now is left alone.
    private static readonly TimeSpan StuckAfter = TimeSpan.FromMinutes(1);

    private static readonly JsonSerializerOptions CheckpointJson = new() { TypeInfoResolver = new DefaultJsonTypeInfoResolver() };

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly ILogger _logger = logger ?? NullLogger<RefundService>.Instance;

    public async Task<RefundResult> RequestAsync(
        string customerId, string orderNumber, string reason, CancellationToken cancellationToken = default)
    {
        Order? order = await shop.GetOrderAsync(customerId, orderNumber, cancellationToken).ConfigureAwait(false);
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
        if (!await shop.TryAddRefundAsync(refund, cancellationToken).ConfigureAwait(false))
        {
            Refund? existing = (await shop.GetCustomerRefundsAsync(customerId, cancellationToken).ConfigureAwait(false))
                .FirstOrDefault(other => other.OrderNumber == order.Number && other.Status != RefundStatus.Rejected);
            return new(null, $"Order {order.Number} already has a refund. {(existing is null ? null : Describe(existing))}");
        }

        try
        {
            await StartAsync(refund, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            // It is saved, so RecoverAsync finishes it, and calling it failed would be wrong.
            _logger.LogError(exception, "Refund {RefundId} was not finished and will be tried again.", refund.Id);
        }

        return await DescribeAsync(refund.Id, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Resumes the paused workflow with a manager's decision, or applies the decision without it when that cannot be done.</summary>
    public async Task<RefundResult> DecideAsync(
        string refundId, bool approved, string manager, CancellationToken cancellationToken = default)
    {
        Refund refund = await shop.GetRefundAsync(refundId, cancellationToken).ConfigureAwait(false)
            ?? throw new ArgumentException($"There is no refund '{refundId}'.", nameof(refundId));
        if (refund is not { Status: RefundStatus.AwaitingApproval, WorkflowSessionId: { } sessionId, CheckpointId: { } checkpointId })
        {
            return new(refund, Describe(refund));
        }

        var decision = new RefundDecision(refundId, approved, manager);
        try
        {
            return await ResumeAsync(refund, new CheckpointInfo(sessionId, checkpointId), decision, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is KeyNotFoundException or InvalidDataException)
        {
            // It is gone when the customer's data was deleted while this refund was being requested, and it does not fit when
            // the workflow's steps were changed while the refund waited. The decision is all that was left to do. Starting the
            // workflow again would ask its first step again, which could pay a refund that the manager has just rejected.
            _logger.LogWarning(exception, "The workflow of refund {RefundId} cannot be resumed; the decision is applied without it.", refundId);
            await SettleAsync(decision, cancellationToken).ConfigureAwait(false);
            return await DescribeAsync(refundId, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<RefundResult> ResumeAsync(
        Refund refund, CheckpointInfo paused, RefundDecision decision, CancellationToken cancellationToken)
    {
        await using Run run = await InProcessExecution
            .ResumeAsync(BuildWorkflow(), paused, CheckpointsOf(refund), cancellationToken).ConfigureAwait(false);
        ExternalRequest request = run.OutgoingEvents.OfType<RequestInfoEvent>().Single().Request;
        await run.ResumeAsync([request.CreateResponse(decision)], cancellationToken).ConfigureAwait(false);
        ThrowIfFailed(run);
        return await DescribeAsync(refund.Id, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Finishes refunds that something interrupted before they were paid or their workflow paused. Safe to run at any time and
    /// on every replica.
    /// </summary>
    /// <exception cref="AggregateException">Some refunds failed again. The others are finished.</exception>
    public async Task RecoverAsync(CancellationToken cancellationToken = default)
    {
        List<Exception> failures = [];
        foreach ((RefundStatus status, Func<Refund, CancellationToken, Task> finish) in new (RefundStatus, Func<Refund, CancellationToken, Task>)[]
                 { (RefundStatus.Approved, PayAsync), (RefundStatus.Requested, StartAsync) })
        {
            foreach (Refund refund in await shop.GetRefundsAsync(status, cancellationToken).ConfigureAwait(false))
            {
                // An approved refund has waited since its decision, which can be days after it was asked for.
                if (_clock.GetUtcNow() - (refund.DecidedAt ?? refund.RequestedAt) < StuckAfter)
                {
                    continue;
                }

                try
                {
                    await finish(refund, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
                {
                    failures.Add(exception);
                }
            }
        }

        if (failures.Count > 0)
        {
            throw new AggregateException("Some refunds could not be finished.", failures);
        }
    }

    internal async Task SettleAsync(RefundDecision decision, CancellationToken cancellationToken)
    {
        // The decision is stored before any money moves. When two managers decide at once only one of them gets true here, so a
        // refund that reads as rejected was never paid.
        if (await shop.TryDecideRefundAsync(decision.RefundId, decision.Approved, decision.DecidedBy, _clock.GetUtcNow(), cancellationToken).ConfigureAwait(false) &&
            decision.Approved)
        {
            await PayAsync((await shop.GetRefundAsync(decision.RefundId, cancellationToken).ConfigureAwait(false))!, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    // A crash between the two lines leaves the refund approved, and RecoverAsync comes back here.
    private async Task PayAsync(Refund refund, CancellationToken cancellationToken)
    {
        await (pay?.Invoke(refund, cancellationToken) ?? Task.CompletedTask).ConfigureAwait(false);
        await shop.CompleteRefundAsync(refund.Id, cancellationToken).ConfigureAwait(false);
    }

    private async Task StartAsync(Refund refund, CancellationToken cancellationToken)
    {
        await using Run run = await InProcessExecution
            .RunAsync(
                BuildWorkflow(),
                new RefundToAssess(refund.Id, refund.OrderNumber, refund.Amount, refund.Reason),
                CheckpointsOf(refund),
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
            await shop.PauseRefundAsync(refund.Id, paused.SessionId, paused.CheckpointId, cancellationToken).ConfigureAwait(false);
        }
    }

    // Saved as the customer's, so that they can be deleted with everything else about the customer.
    private CheckpointManager CheckpointsOf(Refund refund) =>
        CheckpointManager.CreateJson(checkpoints.ForUser(refund.CustomerId), CheckpointJson);

    private Workflow BuildWorkflow()
    {
        var assess = new AssessExecutor();
        RequestPort approval = RequestPort.Create<ApprovalNeeded, RefundDecision>(AssessExecutor.ApprovalPort);
        var pay = new PayExecutor(this);
        return new WorkflowBuilder(assess)
            .AddEdge(assess, approval)
            .AddEdge(assess, pay)
            .AddEdge(approval, pay)
            .WithOutputFrom(pay)
            .Build();
    }

    private async Task<RefundResult> DescribeAsync(string refundId, CancellationToken cancellationToken)
    {
        Refund refund = (await shop.GetRefundAsync(refundId, cancellationToken).ConfigureAwait(false))!;
        return new(refund, Describe(refund));
    }

    /// <summary>What a customer is told about the refund.</summary>
    public static string Describe(Refund refund) => refund.Status switch
    {
        RefundStatus.Refunded => $"{refund.Amount:0.00} for order {refund.OrderNumber} has been refunded.",
        RefundStatus.Approved => $"The refund of {refund.Amount:0.00} for order {refund.OrderNumber} is approved and will be paid shortly.",
        RefundStatus.Rejected => $"The refund for order {refund.OrderNumber} was declined.",
        RefundStatus.AwaitingApproval => $"The refund for order {refund.OrderNumber} is waiting for a manager to approve it.",
        _ => $"The refund for order {refund.OrderNumber} is being processed.",
    };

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
                new RefundDecision(message.RefundId, Approved: true, Refund.Automatic), PayExecutor.ExecutorId, cancellationToken)
            : context.SendMessageAsync(
                new ApprovalNeeded(message.RefundId, message.OrderNumber, message.Amount, message.Reason), ApprovalPort, cancellationToken);
}

[YieldsOutput(typeof(RefundDecision))]
internal sealed class PayExecutor(RefundService refunds) : Executor<RefundDecision>(ExecutorId)
{
    public const string ExecutorId = "pay";

    public override async ValueTask HandleAsync(
        RefundDecision message, IWorkflowContext context, CancellationToken cancellationToken = default)
    {
        await refunds.SettleAsync(message, cancellationToken).ConfigureAwait(false);
        await context.YieldOutputAsync(message, cancellationToken).ConfigureAwait(false);
    }
}
