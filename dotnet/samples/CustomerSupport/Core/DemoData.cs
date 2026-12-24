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

    public static IReadOnlyList<HelpArticle> Articles { get; } =
    [
        new("refunds", "Refunds", "/help/refunds",
            "You can ask for a refund within 60 days of placing an order. Refunds up to 75.00 are paid straight away. Larger refunds are checked by a manager first. Money returns to the original payment method in three to five working days."),
        new("shipping", "Shipping times", "/help/shipping",
            "Orders placed before 14:00 on a working day leave the warehouse the same day. Standard delivery takes two to four working days. Wheels and frames travel by a separate courier and can take a week."),
        new("wheel-warranty", "Wheel warranty", "/help/wheel-warranty",
            "Wheelsets are covered for three years against broken spokes, cracked rims and hub bearing failure in normal use. Crash damage and wear of the braking surface are not covered. Keep the serial number printed near the valve hole."),
        new("chain-fitting", "Choosing and fitting a chain", "/help/chain-fitting",
            "Match the chain to the number of sprockets on your cassette: an 11-speed cassette needs an 11-speed chain. Shorten the new chain to the length of the old one, and never reuse a joining pin."),
        new("wax", "Using wax lubricant", "/help/wax",
            "Strip all oil from the chain with degreaser before the first wax. Apply wax to the inside of the rollers, let it dry for at least four hours, and top it up every 300 kilometres or after a wet ride."),
        new("torque", "Torque settings", "/help/torque",
            "Tighten stem bolts to 5 Nm and seatpost clamps to 6 Nm unless the part is marked otherwise. Carbon parts need assembly paste. A torque wrench should be recalibrated once a year."),
    ];
}
