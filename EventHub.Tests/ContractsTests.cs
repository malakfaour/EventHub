using EventHub.Contracts;

namespace EventHub.Tests;

public class ContractsTests
{
    /// <summary>Does an AMQP topic binding pattern match a routing key? '*' is one word, '#' is zero or more words.</summary>
    private static bool Matches(string pattern, string key) => Match(pattern.Split('.'), 0, key.Split('.'), 0);

    private static bool Match(string[] p, int pi, string[] k, int ki)
    {
        if (pi == p.Length) return ki == k.Length;
        if (p[pi] == "#") return Enumerable.Range(ki, k.Length - ki + 1).Any(next => Match(p, pi + 1, k, next));
        if (ki == k.Length) return false;
        return (p[pi] == "*" || p[pi] == k[ki]) && Match(p, pi + 1, k, ki + 1);
    }

    [Fact]
    public void Topic_matcher_works_like_rabbitmq()
    {
        Assert.True(Matches("order.*.catering", "order.placed.catering"));
        Assert.False(Matches("order.*.catering", "order.placed.sound"));
        Assert.True(Matches("order.#", "order.status.changed"));
        Assert.True(Matches("catalog.#", "catalog.availability.changed"));
        Assert.False(Matches("payment.completed", "order.placed"));
    }

    [Theory]
    [InlineData(typeof(OrderStatusChanged))]
    [InlineData(typeof(OrderRejected))]
    [InlineData(typeof(InvoiceIssued))]
    [InlineData(typeof(CatalogPublished))]
    [InlineData(typeof(ItemAvailabilityChanged))]
    [InlineData(typeof(PaymentCompleted))]
    public void Every_message_route_ends_in_a_queue_that_is_bound_for_it(Type type)
    {
        var route = MessageRoutes.For(type);
        // categorized messages need a category in the key; use a real one for the check
        var key = typeof(ICategorized).IsAssignableFrom(type) ? route.RoutingKey + "." + SupplyCategories.Catering : route.RoutingKey;

        var queues = Topology.Bindings.Where(b => b.Exchange == route.Exchange && b.RoutingKeys.Any(r => Matches(r, key))).ToList();

        Assert.NotEmpty(queues);   // a message that no queue receives would be lost silently
    }

    [Fact]
    public void An_order_for_each_category_reaches_exactly_its_own_queue()
    {
        foreach (var category in SupplyCategories.All)
        {
            var key = $"order.placed.{category}";
            var queues = Topology.Bindings.Where(b => b.Exchange == Topology.EventHubExchange && b.RoutingKeys.Any(r => Matches(r, key)))
                .Select(b => b.Queue).ToList();
            Assert.Equal([Topology.Queues.SupplierOrders(category)], queues);
        }
    }

    [Fact]
    public void Both_directions_are_covered_by_the_contracts()
    {
        var exchanges = MessageRoutes.AllTypes.Select(t => MessageRoutes.For(t).Exchange).Distinct().ToList();
        Assert.Contains(Topology.EventHubExchange, exchanges);
        Assert.Contains(Topology.SupplierExchange, exchanges);
        Assert.True(MessageRoutes.AllTypes.Count >= 4);
    }

    [Fact]
    public void A_message_survives_serialization()
    {
        var original = new SupplyOrderPlaced(Guid.NewGuid(), Guid.NewGuid(), "Gala", Guid.NewGuid(), "Org", "o@x.com", Guid.NewGuid(),
            SupplyCategories.Sound, new DateTime(2027, 1, 5, 18, 0, 0, DateTimeKind.Utc), "Hall", "note",
            [new OrderLine(Guid.NewGuid(), "Speaker", "pcs", 2, 40m)]);

        var json = MessageSerializer.SerializeToString(original);
        var copy = (SupplyOrderPlaced)MessageSerializer.Deserialize(json, typeof(SupplyOrderPlaced))!;

        Assert.Equal(original.MessageId, copy.MessageId);   // the id used for duplicate detection travels with it
        Assert.Equal(original.OrderId, copy.OrderId);
        Assert.Equal(original.Category, copy.Category);
        Assert.Equal(original.Lines[0].Quantity, copy.Lines[0].Quantity);
    }

    [Fact]
    public void An_old_invoice_message_without_a_number_still_reads()
    {
        var id = Guid.NewGuid();
        var json = $$"""{"invoiceId":"{{id}}","orderId":"{{Guid.NewGuid()}}","supplierId":"{{Guid.NewGuid()}}","amount":50,"currency":"USD","issuedAtUtc":"2027-01-01T00:00:00Z","dueAtUtc":"2027-01-15T00:00:00Z"}""";

        var message = (InvoiceIssued)MessageSerializer.Deserialize(json, typeof(InvoiceIssued))!;

        Assert.Equal(id, message.InvoiceId);
        Assert.Null(message.Number);
    }
}
