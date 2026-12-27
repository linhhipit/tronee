using Microsoft.EntityFrameworkCore;
using Npgsql;
using Tronee.Api.Features.Auth.Persistence;
using Tronee.Api.Features.Billing.Persistence;
using Tronee.Api.Features.Communication.Chat;
using Tronee.Api.Features.Communication.Notifications;
using Tronee.Api.Features.Communication.Support;
using Tronee.Api.Features.Contracts.Persistence;
using Tronee.Api.Features.Kyc;
using Tronee.Api.Features.Payments.Persistence;
using Tronee.Api.Features.Property;
using Tronee.Api.Features.Rental.Persistence;

namespace Tronee.Api.Infrastructure;

public sealed class TroneeDbContext(DbContextOptions<TroneeDbContext> options) : DbContext(options)
{
    internal static void ConfigurePostgres(DbContextOptionsBuilder options, NpgsqlDataSource source) =>
        options.UseNpgsql(source, database => database.SetPostgresVersion(17, 0));

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        AuthPersistence.Configure(modelBuilder);
        KycPersistence.Configure(modelBuilder);
        NotificationRow.Configure(modelBuilder);
        PropertyPersistence.Configure(modelBuilder);
        RentalPersistence.Configure(modelBuilder);
        ContractPersistence.Configure(modelBuilder);
        InvoicePersistence.Configure(modelBuilder);
        ChatPersistence.Configure(modelBuilder);
        SupportPersistence.Configure(modelBuilder);
        BankPersistence.Configure(modelBuilder);
        PaymentPersistence.Configure(modelBuilder);
    }
}
