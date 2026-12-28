using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using MongoDB.Driver;

namespace CustomerSupport;

/// <summary>
/// Tells the open pages of this process that a refund changed, whichever process changed it. One change stream serves them
/// all, because each stream keeps a connection to the database busy.
/// </summary>
/// <remarks>
/// It only says whose refunds to read again, so it does no harm to be told late or twice. When changes may have been missed,
/// it says so for everyone.
/// </remarks>
public sealed class RefundFeed(Shop shop, ILogger<RefundFeed> logger) : BackgroundService
{
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(3);

    /// <summary>
    /// Raised with the customer whose refund changed, or null when it can be anyone's. Handlers run one after another on the
    /// feed's own thread, so they must return at once and must not throw.
    /// </summary>
    public event Action<string?>? Changed;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (true)
        {
            try
            {
                using IChangeStreamCursor<ChangeStreamDocument<Refund>> changes =
                    await shop.WatchRefundsAsync(stoppingToken).ConfigureAwait(false);
                // Nobody was listening before now, so everyone reads once more.
                Changed?.Invoke(null);
                // The driver resumes the stream by itself after a lost connection or a failover.
                while (await changes.MoveNextAsync(stoppingToken).ConfigureAwait(false))
                {
                    // A deleted refund has no document any more, so whose it was is not known.
                    foreach (string? customerId in changes.Current.Select(static change => change.FullDocument?.CustomerId).Distinct())
                    {
                        Changed?.Invoke(customerId);
                    }
                }

                logger.LogWarning("The stream of refund changes ended and is opened again.");
            }
            catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning(exception, "Refund changes cannot be followed right now. Pages show them when they are loaded.");
            }

            await Task.Delay(RetryDelay, stoppingToken).ConfigureAwait(false);
        }
    }
}
