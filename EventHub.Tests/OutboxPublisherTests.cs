using System.Text;
using EventHub.Contracts;
using EventHub.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace EventHub.Tests;

/// <summary>Tests the publishing side of the outbox with fake dependencies (no RabbitMQ, no database).</summary>
public class OutboxPublisherTests
{
    private readonly Mock<IOutboxStore> _store = new();
    private readonly Mock<IMessageLog> _log = new();
    private readonly Mock<IMessagePublisher> _publisher = new();

    private OutboxPublisher CreatePublisher()
    {
        var services = new ServiceCollection();
        services.AddSingleton(_store.Object);
        services.AddSingleton(_log.Object);
        var provider = services.BuildServiceProvider();
        return new OutboxPublisher(provider.GetRequiredService<IServiceScopeFactory>(), _publisher.Object,
            NullLogger<OutboxPublisher>.Instance);
    }

    private static OutboxItem ItemFor(MessageBase message) =>
        new(message.MessageId, message.GetType().Name, MessageSerializer.SerializeToString(message), message.CorrelationId);

    private static SupplyOrderPlaced Order(string category) =>
        new(Guid.NewGuid(), Guid.NewGuid(), "Gala", Guid.NewGuid(), "Org", "o@x.com", Guid.NewGuid(), category,
            DateTime.UtcNow.AddDays(5), "Hall", null, [new OrderLine(Guid.NewGuid(), "Chairs", "pcs", 10, 2m)]);

    [Fact]
    public async Task Pending_messages_are_published_to_their_route_and_marked_as_sent()
    {
        var order = Order(SupplyCategories.Catering);
        _store.Setup(s => s.GetPendingAsync(20, It.IsAny<CancellationToken>())).ReturnsAsync([ItemFor(order)]);

        var sent = await CreatePublisher().PublishPendingAsync(CancellationToken.None);

        Assert.Equal(1, sent);
        _publisher.Verify(p => p.PublishRawAsync(Topology.EventHubExchange, "order.placed.catering", nameof(SupplyOrderPlaced),
            order.MessageId, order.CorrelationId, It.IsAny<ReadOnlyMemory<byte>>(), It.IsAny<CancellationToken>()), Times.Once);
        _store.Verify(s => s.MarkPublishedAsync(order.MessageId, It.IsAny<CancellationToken>()), Times.Once);
        _log.Verify(l => l.RecordAsync(It.Is<MessageLogEntry>(e => e.Direction == MessageDirection.Published && e.Type == nameof(SupplyOrderPlaced)),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task The_published_body_is_the_stored_json()
    {
        var order = Order(SupplyCategories.Sound);
        var item = ItemFor(order);
        _store.Setup(s => s.GetPendingAsync(20, It.IsAny<CancellationToken>())).ReturnsAsync([item]);
        ReadOnlyMemory<byte> body = default;
        _publisher.Setup(p => p.PublishRawAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Guid>(),
                It.IsAny<Guid>(), It.IsAny<ReadOnlyMemory<byte>>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, string, Guid, Guid, ReadOnlyMemory<byte>, CancellationToken>((_, _, _, _, _, b, _) => body = b)
            .Returns(Task.CompletedTask);

        await CreatePublisher().PublishPendingAsync(CancellationToken.None);

        Assert.Equal(item.Payload, Encoding.UTF8.GetString(body.Span));
    }

    [Fact]
    public async Task When_the_broker_fails_the_message_stays_unsent_and_the_batch_stops()
    {
        var first = Order(SupplyCategories.Catering);
        var second = Order(SupplyCategories.Decoration);
        _store.Setup(s => s.GetPendingAsync(20, It.IsAny<CancellationToken>())).ReturnsAsync([ItemFor(first), ItemFor(second)]);
        _publisher.Setup(p => p.PublishRawAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), first.MessageId,
                It.IsAny<Guid>(), It.IsAny<ReadOnlyMemory<byte>>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new IOException("broker down"));

        await Assert.ThrowsAsync<IOException>(() => CreatePublisher().PublishPendingAsync(CancellationToken.None));

        _store.Verify(s => s.MarkPublishedAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
        _store.Verify(s => s.MarkFailedAsync(first.MessageId, "broker down", It.IsAny<CancellationToken>()), Times.Once);
        // the second message was not tried, so message order is kept
        _publisher.Verify(p => p.PublishRawAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), second.MessageId,
            It.IsAny<Guid>(), It.IsAny<ReadOnlyMemory<byte>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task An_unknown_message_type_is_recorded_as_failed()
    {
        var item = new OutboxItem(Guid.NewGuid(), "NotAMessage", "{}", Guid.NewGuid());
        _store.Setup(s => s.GetPendingAsync(20, It.IsAny<CancellationToken>())).ReturnsAsync([item]);

        await Assert.ThrowsAsync<InvalidOperationException>(() => CreatePublisher().PublishPendingAsync(CancellationToken.None));

        _store.Verify(s => s.MarkFailedAsync(item.Id, It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task With_nothing_pending_nothing_is_published()
    {
        _store.Setup(s => s.GetPendingAsync(20, It.IsAny<CancellationToken>())).ReturnsAsync([]);
        Assert.Equal(0, await CreatePublisher().PublishPendingAsync(CancellationToken.None));
        _publisher.VerifyNoOtherCalls();
    }
}
