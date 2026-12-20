using Microsoft.EntityFrameworkCore;
using Dragonfire.Outbox.EntityFrameworkCore.Configurations;

namespace Dragonfire.Outbox.EntityFrameworkCore.Extensions;

public static class ModelBuilderExtensions
{
    /// <summary>
    /// Maps all outbox tables into YOUR model. Careful: it also sets your model's DEFAULT schema to
    /// <paramref name="schema"/>, moving every table of your DbContext that has no explicit schema.
    /// </summary>
    [Obsolete("Sets your DbContext's default schema as a side effect. Create the outbox schema with OutboxDbContext migrations " +
              "(or docs/sql), and use modelBuilder.AddOutboxMessages() for automatic capture.")]
    public static ModelBuilder ApplyOutboxConfigurations(this ModelBuilder modelBuilder, string schema = "outbox")
    {
        modelBuilder.HasDefaultSchema(schema);
        modelBuilder.ApplyConfiguration(new OutboxMessageConfiguration());
        modelBuilder.ApplyConfiguration(new WebhookSubscriptionConfiguration());
        modelBuilder.ApplyConfiguration(new DeliveryAttemptConfiguration());
        return modelBuilder;
    }
}
