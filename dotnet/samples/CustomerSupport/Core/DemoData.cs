namespace CustomerSupport;

/// <summary>A fictional shop's data, written for this sample.</summary>
public static class DemoData
{
    public static IReadOnlyList<Customer> Customers { get; } = [new("c-ines", "Ines"), new("c-tomasz", "Tomasz")];

    public static IReadOnlyList<Order> Orders(DateTimeOffset now) =>
    [
        new("SW-1001", "c-ines", now.AddDays(-6), "delivered", [new("CHN-11", "11-speed chain", 1, 34.50m), new("LUB-WX", "Wax lubricant", 2, 9.75m)]),
        new("SW-1002", "c-ines", now.AddDays(-12), "delivered", [new("WHL-G28", "Gravel wheelset 28 mm", 1, 489.00m)]),
        new("SW-1003", "c-ines", now.AddDays(-140), "delivered", [new("PMP-FL", "Floor pump", 1, 52.00m)]),
        new("SW-1004", "c-tomasz", now.AddDays(-2), "shipped", [new("TRQ-5", "Torque wrench 2-20 Nm", 1, 68.00m)]),
    ];
}
