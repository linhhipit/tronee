using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Auth.Persistence;

namespace Tronee.Api.Features.Payments.Persistence;

internal sealed class BankAccountRow
{
    public Guid Id { get; init; }
    public Guid? OwnerUserId { get; init; }
    public required string BankBin { get; init; }
    public required byte[] AccountNumberEncrypted { get; init; }
    public required string AccountHolderName { get; init; }
    public DateTimeOffset? VerifiedAt { get; init; }
    public DateTimeOffset? DisabledAt { get; init; }
}

internal sealed class BankAccountConnectionRow
{
    public Guid Id { get; init; }
    public Guid BankAccountId { get; init; }
    public required string Provider { get; init; }
    public required string ExternalConnectionId { get; init; }
    public required string Status { get; init; }
}

internal static class BankPersistence
{
    public static void Configure(ModelBuilder model)
    {
        var accounts = model.Entity<BankAccountRow>();
        accounts.ToTable("BankAccounts", table => table.HasCheckConstraint("CK_BankAccounts_Details", """
            btrim("BankBin") <> '' AND btrim("AccountHolderName") <> '' AND octet_length("AccountNumberEncrypted") > 0
            """));
        accounts.HasKey(row => row.Id);
        accounts.Property(row => row.Id).ValueGeneratedNever();
        accounts.HasOne<AuthUser>().WithMany().HasForeignKey(row => row.OwnerUserId).OnDelete(DeleteBehavior.Restrict);

        var connections = model.Entity<BankAccountConnectionRow>();
        connections.ToTable("BankAccountConnections", table => table.HasCheckConstraint("CK_BankAccountConnections_Details", """
            btrim("Provider") <> '' AND btrim("ExternalConnectionId") <> '' AND btrim("Status") <> ''
            """));
        connections.HasKey(row => row.Id);
        connections.Property(row => row.Id).ValueGeneratedNever();
        connections.HasOne<BankAccountRow>().WithMany().HasForeignKey(row => row.BankAccountId).OnDelete(DeleteBehavior.Restrict);
        connections.HasIndex(row => new { row.Provider, row.ExternalConnectionId }).IsUnique();
    }
}
