using EventHub.Contracts;
using EventHub.Messaging;
using EventHub.Web.Models;
using EventHub.Web.Repositories;
using EventHub.Web.Services;
using EventHub.Web.ViewModels;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace EventHub.Tests;

/// <summary>What the Event Hub does with the InvoiceIssued message it consumes, and the PaymentCompleted it publishes.</summary>
public class InvoiceMessageHandlingTests
{
    private readonly Mock<IInvoiceRepository> _invoices = new();
    private readonly Mock<IOrderRepository> _orders = new();
    private readonly Mock<IPaymentGateway> _gateway = new();
    private readonly Mock<IOutbox> _outbox = new();
    private readonly Mock<IRealtimeNotifier> _live = new();

    private InvoiceService Create() =>
        new(_invoices.Object, _orders.Object, _gateway.Object, _outbox.Object, NullLogger<InvoiceService>.Instance, _live.Object);

    private static SupplyOrder OrderFor(Guid supplierId, Guid organizerId) =>
        new() { Id = Guid.NewGuid(), SupplierId = supplierId, OrganizerId = organizerId, SupplierName = "Royal Feast", Event = new Event { Name = "Gala" } };

    private static InvoiceIssued Issued(SupplyOrder order, string? number = "INV-1") =>
        new(Guid.NewGuid(), order.Id, order.SupplierId, 120m, "USD", DateTime.UtcNow, DateTime.UtcNow.AddDays(14), number);

    private static PayInvoiceViewModel Card => new() { CardHolder = "A", CardNumber = "4242424242424242", Expiry = "12/99", Cvv = "123" };

    [Fact]
    public async Task A_received_invoice_is_stored_with_the_suppliers_number()
    {
        var order = OrderFor(Guid.NewGuid(), Guid.NewGuid());
        var message = Issued(order, " INV-77 ");
        _orders.Setup(o => o.GetAsync(order.Id, It.IsAny<CancellationToken>())).ReturnsAsync(order);

        await Create().ApplyIssuedAsync(message);

        _invoices.Verify(i => i.AddAsync(It.Is<Invoice>(x => x.Id == message.InvoiceId && x.Amount == 120m && x.SupplierNumber == "INV-77"),
            It.IsAny<CancellationToken>()), Times.Once);
        _invoices.Verify(i => i.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Receiving_the_same_invoice_twice_stores_it_once()
    {
        var order = OrderFor(Guid.NewGuid(), Guid.NewGuid());
        var message = Issued(order);
        _invoices.Setup(i => i.GetAsync(message.InvoiceId, It.IsAny<CancellationToken>())).ReturnsAsync(new Invoice { Id = message.InvoiceId });

        await Create().ApplyIssuedAsync(message);

        _invoices.Verify(i => i.AddAsync(It.IsAny<Invoice>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task An_invoice_for_an_unknown_order_is_rejected_so_the_message_is_retried()
    {
        var order = OrderFor(Guid.NewGuid(), Guid.NewGuid());
        await Assert.ThrowsAsync<InvalidOperationException>(() => Create().ApplyIssuedAsync(Issued(order)));
    }

    [Fact]
    public async Task An_invoice_from_the_wrong_supplier_is_rejected()
    {
        var order = OrderFor(Guid.NewGuid(), Guid.NewGuid());
        var message = Issued(order) with { SupplierId = Guid.NewGuid() };
        _orders.Setup(o => o.GetAsync(order.Id, It.IsAny<CancellationToken>())).ReturnsAsync(order);

        await Assert.ThrowsAsync<InvalidOperationException>(() => Create().ApplyIssuedAsync(message));
    }

    private Invoice DueInvoice(Guid organizerId)
    {
        var order = OrderFor(Guid.NewGuid(), organizerId);
        var invoice = new Invoice { Id = Guid.NewGuid(), OrderId = order.Id, SupplierId = order.SupplierId, Order = order, Amount = 120m, Currency = "USD" };
        _invoices.Setup(i => i.GetAsync(invoice.Id, It.IsAny<CancellationToken>())).ReturnsAsync(invoice);
        return invoice;
    }

    [Fact]
    public async Task Paying_marks_the_invoice_paid_and_queues_a_payment_message()
    {
        var organizer = Guid.NewGuid();
        var invoice = DueInvoice(organizer);
        _gateway.Setup(g => g.ChargeAsync(It.IsAny<PaymentRequest>(), It.IsAny<CancellationToken>())).ReturnsAsync(new PaymentResult(true, "PAY-1", null));

        var error = await Create().PayAsync(invoice.Id, organizer, Card);

        Assert.Null(error);
        Assert.Equal(InvoiceStatus.Paid, invoice.Status);
        _outbox.Verify(o => o.Enqueue(It.Is<PaymentCompleted>(m =>
            m.InvoiceId == invoice.Id && m.OrderId == invoice.OrderId && m.SupplierId == invoice.SupplierId &&
            m.Amount == 120m && m.ProviderReference == "PAY-1")), Times.Once);
    }

    [Fact]
    public async Task A_declined_card_changes_nothing_and_sends_nothing()
    {
        var organizer = Guid.NewGuid();
        var invoice = DueInvoice(organizer);
        _gateway.Setup(g => g.ChargeAsync(It.IsAny<PaymentRequest>(), It.IsAny<CancellationToken>())).ReturnsAsync(new PaymentResult(false, null, "Your card was declined."));

        var error = await Create().PayAsync(invoice.Id, organizer, Card);

        Assert.Equal("Your card was declined.", error);
        Assert.Equal(InvoiceStatus.Due, invoice.Status);
        _outbox.Verify(o => o.Enqueue(It.IsAny<PaymentCompleted>()), Times.Never);
    }

    [Fact]
    public async Task Another_organizer_cannot_pay_the_invoice()
    {
        var invoice = DueInvoice(Guid.NewGuid());
        await Assert.ThrowsAsync<InvalidOperationException>(() => Create().PayAsync(invoice.Id, Guid.NewGuid(), Card));
        _gateway.Verify(g => g.ChargeAsync(It.IsAny<PaymentRequest>(), It.IsAny<CancellationToken>()), Times.Never);
    }
}
