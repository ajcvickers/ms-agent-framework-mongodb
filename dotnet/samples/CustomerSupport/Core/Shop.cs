using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.Bson.Serialization.Serializers;
using MongoDB.Driver;

namespace CustomerSupport;

/// <summary>The shop's own data: customers, orders and refunds, in ordinary collections next to the agent's.</summary>
public sealed class Shop(IMongoDatabase database)
{
    private readonly IMongoCollection<Customer> _customers = database.GetCollection<Customer>("customers");
    private readonly IMongoCollection<Order> _orders = database.GetCollection<Order>("orders");
    private readonly IMongoCollection<Refund> _refunds = database.GetCollection<Refund>("refunds");

    static Shop()
    {
        var date = new DateTimeOffsetSerializer(BsonType.DateTime);
        var money = new DecimalSerializer(BsonType.Decimal128);
        BsonClassMap.RegisterClassMap<OrderLine>(map =>
        {
            map.AutoMap();
            map.MapMember(line => line.UnitPrice).SetSerializer(money);
        });
        BsonClassMap.RegisterClassMap<Order>(map =>
        {
            map.AutoMap();
            map.MapIdMember(order => order.Number);
            map.MapMember(order => order.PlacedAt).SetSerializer(date);
        });
        BsonClassMap.RegisterClassMap<Refund>(map =>
        {
            map.AutoMap();
            map.MapMember(refund => refund.Amount).SetSerializer(money);
            map.MapMember(refund => refund.RequestedAt).SetSerializer(date);
            map.MapMember(refund => refund.DecidedAt).SetSerializer(new NullableSerializer<DateTimeOffset>(date));
            map.MapMember(refund => refund.Status).SetSerializer(new EnumSerializer<RefundStatus>(BsonType.String));
        });
    }

    public async Task<IReadOnlyList<Customer>> GetCustomersAsync(CancellationToken cancellationToken = default) =>
        await _customers.Find(FilterDefinition<Customer>.Empty).SortBy(customer => customer.Name)
            .ToListAsync(cancellationToken).ConfigureAwait(false);

    public async Task<IReadOnlyList<Order>> GetOrdersAsync(string customerId, CancellationToken cancellationToken = default) =>
        await _orders.Find(order => order.CustomerId == customerId).SortByDescending(order => order.PlacedAt)
            .ToListAsync(cancellationToken).ConfigureAwait(false);

    /// <summary>Returns the order only when it belongs to <paramref name="customerId"/>.</summary>
    public async Task<Order?> GetOrderAsync(
        string customerId, string orderNumber, CancellationToken cancellationToken = default) =>
        await _orders.Find(order => order.Number == orderNumber && order.CustomerId == customerId)
            .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);

    /// <summary>Saves a new refund. Returns false when the order already has one that was not rejected.</summary>
    public async Task<bool> TryAddRefundAsync(Refund refund, CancellationToken cancellationToken = default)
    {
        try
        {
            await _refunds.InsertOneAsync(refund, cancellationToken: cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (MongoWriteException exception) when (exception.WriteError.Category == ServerErrorCategory.DuplicateKey)
        {
            return false;
        }
    }

    public async Task<Refund?> GetRefundAsync(string refundId, CancellationToken cancellationToken = default) =>
        await _refunds.Find(refund => refund.Id == refundId).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);

    public async Task<IReadOnlyList<Refund>> GetRefundsAsync(RefundStatus status, CancellationToken cancellationToken = default) =>
        await _refunds.Find(refund => refund.Status == status).SortBy(refund => refund.RequestedAt)
            .ToListAsync(cancellationToken).ConfigureAwait(false);

    /// <summary>The customer's refunds, newest first.</summary>
    public async Task<IReadOnlyList<Refund>> GetCustomerRefundsAsync(string customerId, CancellationToken cancellationToken = default) =>
        await _refunds.Find(refund => refund.CustomerId == customerId).SortByDescending(refund => refund.RequestedAt)
            .ToListAsync(cancellationToken).ConfigureAwait(false);

    /// <summary>Reports every change to a refund from now on, with the refund as it is when the change is read.</summary>
    public Task<IChangeStreamCursor<ChangeStreamDocument<Refund>>> WatchRefundsAsync(CancellationToken cancellationToken = default) =>
        _refunds.WatchAsync(new ChangeStreamOptions { FullDocument = ChangeStreamFullDocumentOption.UpdateLookup }, cancellationToken);

    /// <summary>Records where the refund's workflow paused. Does nothing once the refund has been decided.</summary>
    public Task PauseRefundAsync(
        string refundId, string workflowSessionId, string checkpointId, CancellationToken cancellationToken = default) =>
        _refunds.UpdateOneAsync(
            refund => refund.Id == refundId && (refund.Status == RefundStatus.Requested || refund.Status == RefundStatus.AwaitingApproval),
            Builders<Refund>.Update
                .Set(refund => refund.Status, RefundStatus.AwaitingApproval)
                .Set(refund => refund.WorkflowSessionId, workflowSessionId)
                .Set(refund => refund.CheckpointId, checkpointId),
            cancellationToken: cancellationToken);

    /// <summary>
    /// Approves or rejects an undecided refund. Returns false when it was already decided: only the caller that gets true for
    /// an approval may pay.
    /// </summary>
    public async Task<bool> TryDecideRefundAsync(
        string refundId, bool approved, string decidedBy, DateTimeOffset decidedAt, CancellationToken cancellationToken = default)
    {
        UpdateResult result = await _refunds.UpdateOneAsync(
            Builders<Refund>.Filter.Eq(refund => refund.Id, refundId) &
            Builders<Refund>.Filter.In(refund => refund.Status, [RefundStatus.Requested, RefundStatus.AwaitingApproval]),
            Builders<Refund>.Update
                .Set(refund => refund.Status, approved ? RefundStatus.Approved : RefundStatus.Rejected)
                .Set(refund => refund.DecidedBy, decidedBy)
                .Set(refund => refund.DecidedAt, decidedAt),
            cancellationToken: cancellationToken).ConfigureAwait(false);
        return result.ModifiedCount == 1;
    }

    /// <summary>Records that an approved refund has been paid.</summary>
    public Task CompleteRefundAsync(string refundId, CancellationToken cancellationToken = default) =>
        _refunds.UpdateOneAsync(
            refund => refund.Id == refundId && refund.Status == RefundStatus.Approved,
            Builders<Refund>.Update.Set(refund => refund.Status, RefundStatus.Refunded),
            cancellationToken: cancellationToken);

    /// <summary>Creates the indexes and loads the demo data. Safe to run on every start.</summary>
    internal async Task InitializeAsync(CancellationToken cancellationToken)
    {
        await SeedAsync(cancellationToken).ConfigureAwait(false);
        await Task.WhenAll(
            _orders.Indexes.CreateOneAsync(
                new CreateIndexModel<Order>(Builders<Order>.IndexKeys.Ascending(order => order.CustomerId).Descending(order => order.PlacedAt)),
                cancellationToken: cancellationToken),
            _refunds.Indexes.CreateOneAsync(
                new CreateIndexModel<Refund>(
                    Builders<Refund>.IndexKeys.Ascending(refund => refund.OrderNumber),
                    new CreateIndexOptions<Refund>
                    {
                        Name = "one_refund_per_order",
                        Unique = true,
                        PartialFilterExpression = Builders<Refund>.Filter.In(
                            refund => refund.Status, [RefundStatus.Requested, RefundStatus.AwaitingApproval, RefundStatus.Approved, RefundStatus.Refunded]),
                    }),
                cancellationToken: cancellationToken),
            _refunds.Indexes.CreateOneAsync(
                new CreateIndexModel<Refund>(Builders<Refund>.IndexKeys.Ascending(refund => refund.CustomerId).Descending(refund => refund.RequestedAt)),
                cancellationToken: cancellationToken),
            _refunds.Indexes.CreateOneAsync(
                new CreateIndexModel<Refund>(Builders<Refund>.IndexKeys.Ascending(refund => refund.Status).Ascending(refund => refund.RequestedAt)),
                cancellationToken: cancellationToken)).ConfigureAwait(false);
    }

    /// <summary>Deletes the refunds, and dates the demo orders from today again.</summary>
    internal async Task ResetAsync(CancellationToken cancellationToken)
    {
        await _refunds.DeleteManyAsync(FilterDefinition<Refund>.Empty, cancellationToken).ConfigureAwait(false);
        await _orders.DeleteManyAsync(FilterDefinition<Order>.Empty, cancellationToken).ConfigureAwait(false);
        await SeedAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task SeedAsync(CancellationToken cancellationToken)
    {
        foreach (Customer customer in DemoData.Customers)
        {
            await _customers.ReplaceOneAsync(
                existing => existing.Id == customer.Id, customer, new ReplaceOptions { IsUpsert = true }, cancellationToken).ConfigureAwait(false);
        }

        foreach (Order order in DemoData.Orders(DateTimeOffset.UtcNow))
        {
            // Insert only: a restart must not move the order dates that the refund window depends on.
            await _orders.UpdateOneAsync(
                existing => existing.Number == order.Number,
                new BsonDocument("$setOnInsert", WithoutId(order.ToBsonDocument())),
                new UpdateOptions { IsUpsert = true },
                cancellationToken).ConfigureAwait(false);
        }
    }

    private static BsonDocument WithoutId(BsonDocument document)
    {
        document.Remove("_id");
        return document;
    }
}
