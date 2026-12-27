using MongoDB.Bson;

namespace MongoDB.AgentFramework.Tests.RAG;

public sealed class MongoDBSearchFilterTests
{
    [Fact]
    public void EqualRejectsEmptyFieldPath()
    {
        Assert.Throws<ArgumentException>(
            () => MongoDBSearchFilter.Equal(string.Empty, "value"));
    }

    [Fact]
    public void EqualRejectsFieldPathStartingWithDollar()
    {
        Assert.Throws<ArgumentException>(
            () => MongoDBSearchFilter.Equal("$tenant_id", "value"));
    }

    [Fact]
    public void EqualRejectsReservedScoreAlias()
    {
        Assert.Throws<ArgumentException>(
            () => MongoDBSearchFilter.Equal("_ragScore", "value"));
    }

    [Theory]
    [InlineData(null)]
    public void EqualRejectsNullValue(object? value)
    {
        Assert.Throws<ArgumentException>(
            () => MongoDBSearchFilter.Equal("tenant_id", value!));
    }

    [Fact]
    public void EqualRejectsUnsupportedValueType()
    {
        Assert.Throws<ArgumentException>(
            () => MongoDBSearchFilter.Equal("tenant_id", new object()));
    }

    [Fact]
    public void EqualAcceptsEachSupportedScalarType()
    {
        MongoDBSearchFilter.Equal("tenant_id", "tenant-a");
        MongoDBSearchFilter.Equal("active", true);
        MongoDBSearchFilter.Equal("count", 1);
        MongoDBSearchFilter.Equal("count64", 1L);
        MongoDBSearchFilter.Equal("score", 1.5d);
        MongoDBSearchFilter.Equal("owner", Guid.NewGuid());
        MongoDBSearchFilter.Equal("created", DateTime.UtcNow);
        MongoDBSearchFilter.Equal("createdOffset", DateTimeOffset.UtcNow);
        MongoDBSearchFilter.Equal("docId", ObjectId.GenerateNewId());
    }

    // The server stores 1.5 as decimal128 only where the application wrote one, and Search cannot index it: a filter
    // with it would quietly match nothing.
    [Fact]
    public void EqualRejectsADecimal()
    {
        Assert.Throws<ArgumentException>(() => MongoDBSearchFilter.Equal("amount", 1.5m));
    }

    [Fact]
    public void InRejectsValuesOfMoreThanOneKind()
    {
        Assert.Throws<ArgumentException>(() => MongoDBSearchFilter.In("id", ["acme", 42]));
        // Every number is one kind.
        MongoDBSearchFilter.NotIn("id", [1, 2L, 3.5]);
    }

    [Fact]
    public void InRejectsEmptyValueList()
    {
        Assert.Throws<ArgumentException>(
            () => MongoDBSearchFilter.In("tenant_id", []));
    }

    [Fact]
    public void InRejectsTooManyValues()
    {
        object[] values = [.. Enumerable.Range(0, MongoDBSearchFilter.MaxMembershipValues + 1).Select(static i => (object)i)];

        Assert.Throws<ArgumentException>(
            () => MongoDBSearchFilter.In("tenant_id", values));
    }

    [Fact]
    public void InAcceptsBoundedValueList()
    {
        MongoDBSearchFilter filter = MongoDBSearchFilter.In("tenant_id", ["a", "b", "c"]);

        Assert.NotNull(filter);
    }

    [Fact]
    public void NotInAcceptsBoundedValueList()
    {
        MongoDBSearchFilter filter = MongoDBSearchFilter.NotIn("tenant_id", ["a", "b"]);

        Assert.NotNull(filter);
    }

    [Fact]
    public void NumericRangeRequiresAtLeastOneBound()
    {
        Assert.Throws<ArgumentException>(
            () => MongoDBSearchFilter.Range("score", (double?)null, (double?)null));
    }

    [Fact]
    public void NumericRangeAcceptsOneOrBothBounds()
    {
        MongoDBSearchFilter.Range("score", 1.0, 10.0);
        MongoDBSearchFilter.Range("score", 1.0, (double?)null);
        MongoDBSearchFilter.Range("score", (double?)null, 10.0);
    }

    [Fact]
    public void DateRangeRequiresAtLeastOneBound()
    {
        Assert.Throws<ArgumentException>(
            () => MongoDBSearchFilter.Range("created", (DateTimeOffset?)null, (DateTimeOffset?)null));
    }

    [Fact]
    public void DateRangeAcceptsOneOrBothBounds()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        MongoDBSearchFilter.Range("created", now.AddDays(-7), now);
    }

    [Fact]
    public void RangeRejectsMismatchedBoundValueCategories()
    {
        // Not reachable through either public Range overload (each always produces same-category bounds by
        // construction); exercised through the internal constructor directly, consistent with this class's
        // documented "eagerly validated, always fully translatable" invariant.
        ArgumentException exception = Assert.Throws<ArgumentException>(
            () => new MongoDBSearchFilter.RangeFilter(
                "mixed",
                new BsonDouble(1.0),
                new BsonDateTime(DateTime.UtcNow),
                minimumInclusive: true,
                maximumInclusive: true));

        Assert.Contains("value category", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void AndRequiresAtLeastTwoOperands()
    {
        Assert.Throws<ArgumentException>(
            () => MongoDBSearchFilter.And(MongoDBSearchFilter.Equal("tenant_id", "a")));
    }

    [Fact]
    public void OrRequiresAtLeastTwoOperands()
    {
        Assert.Throws<ArgumentException>(
            () => MongoDBSearchFilter.Or(MongoDBSearchFilter.Equal("tenant_id", "a")));
    }

    [Fact]
    public void AndRejectsTooManyOperands()
    {
        MongoDBSearchFilter[] operands = [.. Enumerable
            .Range(0, MongoDBSearchFilter.MaxLogicalOperands + 1)
            .Select(static i => MongoDBSearchFilter.Equal($"field{i}", i))];

        Assert.Throws<ArgumentException>(
            () => MongoDBSearchFilter.And(operands));
    }

    [Fact]
    public void LogicalNestingRejectsExcessiveDepth()
    {
        MongoDBSearchFilter current = MongoDBSearchFilter.And(
            MongoDBSearchFilter.Equal("a", 1),
            MongoDBSearchFilter.Equal("b", 2));

        // Depth starts at 1 for the leaf-combining filter above; keep wrapping until the bound is exceeded.
        Assert.Throws<ArgumentException>(() =>
        {
            for (int depth = 0; depth < MongoDBSearchFilter.MaxNestingDepth + 2; depth++)
            {
                current = MongoDBSearchFilter.And(current, MongoDBSearchFilter.Equal($"guard{depth}", depth));
            }
        });
    }

    [Fact]
    public void AndWithinBoundAcceptsNesting()
    {
        MongoDBSearchFilter current = MongoDBSearchFilter.Equal("a", 1);
        for (int depth = 0; depth < MongoDBSearchFilter.MaxNestingDepth - 1; depth++)
        {
            current = MongoDBSearchFilter.And(current, MongoDBSearchFilter.Equal($"field{depth}", depth));
        }

        Assert.NotNull(current);
    }
}
