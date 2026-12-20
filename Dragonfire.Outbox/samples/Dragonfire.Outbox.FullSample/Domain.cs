using Microsoft.EntityFrameworkCore;
using Dragonfire.Outbox.EntityFrameworkCore;
using Dragonfire.Outbox.Events;

namespace Dragonfire.Outbox.FullSample;

// ── Events: the public contract. Explicit names survive class renames. ──────────

[OutboxEvent("order.placed")]
public sealed record OrderPlaced(Guid OrderId, string Customer, decimal Total);

[OutboxEvent("order.shipped")]
public sealed record OrderShipped(Guid OrderId, string Carrier);

[OutboxEvent("order.cancelled")]
public sealed record OrderCancelled(Guid OrderId, string Reason);

/// <summary>Not tied to an entity: IEntityEvent picks the ordering partition explicitly.</summary>
[OutboxEvent("inventory.reserved")]
public sealed record InventoryReserved(string Sku, int Quantity) : IEntityEvent
{
    public string? EntityId => $"sku:{Sku}";
}

// ── Aggregate: raises events; automatic capture writes them in SaveChanges. ────

public class Order : OutboxEntity
{
    public Guid Id { get; private set; }
    public string Customer { get; private set; } = "";
    public decimal Total { get; private set; }
    public string Status { get; private set; } = "Placed";
    public DateTimeOffset PlacedAt { get; private set; }

    private Order() { }

    public static Order Place(string customer, decimal total)
    {
        var order = new Order { Id = Guid.NewGuid(), Customer = customer, Total = total, PlacedAt = DateTimeOffset.UtcNow };
        order.Raise(new OrderPlaced(order.Id, customer, total));
        return order;
    }

    public void Ship(string carrier)
    {
        if (Status != "Placed") throw new InvalidOperationException($"Order is {Status}.");
        Status = "Shipped";
        Raise(new OrderShipped(Id, carrier));
    }

    public void Cancel(string reason)
    {
        if (Status == "Shipped") throw new InvalidOperationException("Shipped orders cannot be cancelled.");
        Status = "Cancelled";
        Raise(new OrderCancelled(Id, reason));
    }
}

/// <summary>Read model maintained by an in-process handler.</summary>
public class OrderSummary
{
    public Guid OrderId { get; set; }
    public string Customer { get; set; } = "";
    public string Status { get; set; } = "";
    public DateTimeOffset UpdatedAt { get; set; }
}

public class ShopDb : DbContext
{
    public ShopDb(DbContextOptions<ShopDb> options) : base(options) { }

    public DbSet<Order> Orders => Set<Order>();
    public DbSet<OrderSummary> OrderSummaries => Set<OrderSummary>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Order>(b =>
        {
            b.HasKey(o => o.Id);
            b.Property(o => o.Total).HasPrecision(18, 2);
        });
        modelBuilder.Entity<OrderSummary>().HasKey(s => s.OrderId);

        // Required for AutomaticCapture: lets SaveChanges write outbox rows in the same transaction.
        // Excluded from this context's migrations; the outbox schema is owned by OutboxDbContext.
        modelBuilder.AddOutboxMessages();
    }
}
