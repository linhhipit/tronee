using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Billing.Persistence;
using Tronee.Api.Features.Contracts;
using Tronee.Api.Features.Payments.Domain;
using Tronee.Api.Features.Payments.Persistence;
using Tronee.Api.Features.Rental.Application;
using Tronee.Api.Features.Rental.Domain;
using Tronee.Api.Infrastructure;

namespace Tronee.IntegrationTests.Rentals;

// Only the private rental fixture owns these tables. No payment instructions are produced here.
internal sealed partial class SampleProposalStore(ContractTransactions transactions, TroneeDbContext db, TimeProvider clock,
    SampleDepositFund fund, CreditBindingKey key, CreditSourceHistory history, SamplePayoutHistory payouts)
    : ISampleProposalStore, ISampleConfirmationStore
{
    internal const string Schema = """
        CREATE TABLE "SampleProposals" (
            "ContractId" uuid NOT NULL REFERENCES "RentalContracts" ("RentalRequestId"),
            "Revision" integer NOT NULL CHECK ("Revision" > 0),
            "ProposalId" uuid NOT NULL UNIQUE,
            "OwnerId" uuid NOT NULL,
            "TenantId" uuid NOT NULL CHECK ("TenantId" <> "OwnerId"),
            "LandlordAmount" numeric(14,2) NOT NULL CHECK ("LandlordAmount" >= 0),
            "TenantAmount" numeric(14,2) NOT NULL CHECK ("TenantAmount" >= 0),
            "EvidenceReference" text,
            "CreatedAt" timestamptz NOT NULL,
            PRIMARY KEY ("ContractId", "Revision"),
            CHECK (("LandlordAmount" = 0 AND "EvidenceReference" IS NULL) OR
                ("LandlordAmount" > 0 AND "EvidenceReference" IS NOT NULL AND
                    "EvidenceReference" ~ '^fixture/[A-Za-z0-9_-]+$' AND length("EvidenceReference") <= 88))
        );
        CREATE TABLE "SampleProposalRequests" (
            "ContractId" uuid NOT NULL,
            "RequestId" uuid NOT NULL,
            "ExpectedRevision" integer NOT NULL CHECK ("ExpectedRevision" >= 0),
            "Revision" integer NOT NULL,
            PRIMARY KEY ("ContractId", "RequestId"),
            FOREIGN KEY ("ContractId", "Revision") REFERENCES "SampleProposals" ("ContractId", "Revision"),
            CHECK ("Revision" - "ExpectedRevision" IN (0, 1))
        );
        """;

    public Task<SampleProposalResult?> ExecuteAsync(Guid id, Guid actor, ContractSide side,
        SampleProposalInput? input, CancellationToken token) =>
        WithContractAsync<SampleProposalResult>(id, actor, side, (tx, contract, ledger, _) =>
            input is not null && (side != ContractSide.Landlord || input.LandlordAmount > ledger.Balance.Total)
                ? Task.FromResult<SampleProposalResult?>(null)
                : ReadOrProposeAsync(tx, contract, ledger, input, token), token);

    private async Task<T?> WithContractAsync<T>(Guid id, Guid actor, ContractSide side,
        Func<IContractTransaction, RentalContract, Ledger, string, Task<T?>> action, CancellationToken token) where T : class
    {
        if (id != key.DepositId || actor == Guid.Empty)
            return null;

        return await transactions.TransactLockedAsync<T?>(id, async (tx, request) =>
        {
            if (request.Status != RentalRequestStatus.Accepted ||
                tx.Contract is not { Session.Stage: SigningStage.Completed, PhysicalReturn: not null } contract ||
                contract.Status is not (RentalContractStatus.AwaitingHandover or RentalContractStatus.AwaitingSettlement) ||
                contract.Appendices.Any() || contract.Terms != contract.Source.Terms ||
                contract.PrimaryTenantUserId != request.ApplicantUserId ||
                !(side == ContractSide.Landlord && contract.IsManager(actor) ||
                  side == ContractSide.Tenant && actor == contract.PrimaryTenantUserId))
                return null;

            var held = contract.ExpectedHeldDepositAmount;
            if (held <= 0 || !await HasCreditAsync(tx, held, token))
                return null;

            var invoiceStatus = await ReadInvoiceStatusAsync(contract, token);
            if (invoiceStatus is null)
                return null;
            var ledger = await ReadBalanceAsync(contract, held, token);
            return ledger is null ? null : await action(tx, contract, ledger, invoiceStatus);
        }, token, onHistoryMismatch: _ => Task.FromResult<T?>(null), requireMatchingDeadline: true);
    }

    private async Task<bool> HasCreditAsync(IContractTransaction tx, decimal held, CancellationToken token)
    {
        if (!await db.Set<BankTransactionRow>().AnyAsync(row => row.Id == key.TransactionId, token))
            return false;
        await new PaymentStore(db).LockClassifiedHistoryAsync(key.TransactionId, token);
        var decision = await ((IDepositDecisionLock)tx.Rental).LockDepositAsync(key.DepositId, token);
        if (!decision.HasContract || decision.Deposit?.Status != RentalDepositStatus.Held ||
            await db.Set<BankTransactionRow>().AnyAsync(row => row.ConnectionId == key.ConnectionId &&
                row.Direction == TransferDirection.Outgoing, token))
            return false;

        var credit = await new SampleCreditLookup(db, fund, key, history).ReadAsync(token);
        return credit is not null && credit.Id == key.TransactionId && credit.RentalRequestId == key.DepositId &&
            credit.Amount == held;
    }

    private async Task<string?> ReadInvoiceStatusAsync(RentalContract contract, CancellationToken token)
    {
        // A proposal requires issuance, not collection. Never use this check to authorize a payout.
        var invoices = await new FinalInvoiceSource(db).ReadAsync(contract, token);
        if (invoices.Facts.FinalInvoices is not [{ State: BillingState.Paid or BillingState.ValidZero or BillingState.Outstanding }])
            return null;
        var terms = contract.Terms;
        var month = new DateOnly(terms.StartDate.Year, terms.StartDate.Month, 1);
        foreach (var invoice in invoices.Evidence)
        {
            if (month >= terms.EndDate || invoice.BillingMonth != month || invoice.BillToUserId != contract.PrimaryTenantUserId ||
                invoice.State is not (BillingState.Paid or BillingState.ValidZero or BillingState.Outstanding))
                return null;
            month = month.AddMonths(1);
        }
        if (month < terms.EndDate)
            return null;
        // A revision change cannot silently resolve an open dispute on the same invoice.
        if (await db.Database.SqlQuery<bool>($"""
            SELECT EXISTS (SELECT 1 FROM "SampleInvoiceDisputes" d JOIN "Invoices" i ON i."Id" = d."InvoiceId"
                WHERE i."RentalContractId" = {contract.RentalRequestId}) AS "Value"
            """).SingleAsync(token))
            return "Disputed";
        if (invoices.HasOpenEdit)
            return "Editing";
        return invoices.Evidence.Any(row => row.State == BillingState.Outstanding) ? "Outstanding" : "Clear";
    }

    private async Task<SampleProposalResult?> ReadOrProposeAsync(IContractTransaction tx, RentalContract contract,
        Ledger ledger, SampleProposalInput? input, CancellationToken token)
    {
        var id = contract.RentalRequestId;
        var balance = ledger.Balance;
        var owner = contract.Source.LandlordUserId;
        var tenant = contract.PrimaryTenantUserId;
        // Never hide a bad latest row by projecting an older revision as current.
        if (await db.Database.SqlQuery<bool>($"""
            SELECT EXISTS (SELECT 1 FROM "SampleProposals" WHERE "ContractId" = {id}
                AND ("OwnerId" <> {owner} OR "TenantId" <> {tenant})) AS "Value"
            """).SingleAsync(token))
            return null;
        var versions = await db.Database.SqlQuery<SampleProposalView>($"""
            SELECT "ProposalId", "Revision", "LandlordAmount", "TenantAmount", "EvidenceReference", "CreatedAt"
            FROM "SampleProposals"
            WHERE "ContractId" = {id}
            ORDER BY "Revision"
            """).ToListAsync(token);
        if ((versions.Count > 0) != (contract.Status == RentalContractStatus.AwaitingSettlement) ||
            versions.Where((row, index) => row.Revision != index + 1 || row.LandlordAmount + row.TenantAmount != balance.Total).Any())
            return null;

        var latest = versions.LastOrDefault();
        if (!await MatchesOriginsAsync(contract, versions, ledger, token))
            return null;
        if (input is null)
            return latest is null ? null : new(latest);

        bool Matches(SampleProposalView row) =>
            row.LandlordAmount == input.LandlordAmount && row.EvidenceReference == input.EvidenceReference;

        // Resolve a lost response before checking the current revision, even after a later amendment.
        var prior = await db.Database.SqlQuery<RequestRow>($"""
            SELECT "ExpectedRevision", "Revision" FROM "SampleProposalRequests"
            WHERE "ContractId" = {id} AND "RequestId" = {input.RequestId}
            """).SingleOrDefaultAsync(token);
        if (prior is not null)
            return prior.ExpectedRevision == input.ExpectedRevision && prior.Revision <= versions.Count &&
                Matches(versions[prior.Revision - 1]) ? new(versions[prior.Revision - 1]) : null;

        if (ledger.InFlight is not null || input.ExpectedRevision != versions.Count)
            return null;

        if (!balance.Allows(input.LandlordAmount))
            return new(null, new(balance.LandlordReceived, balance.TenantReceived));

        if (latest is null || !Matches(latest))
        {
            var now = clock.GetUtcNow();
            now = now.AddTicks(-(now.Ticks % TimeSpan.TicksPerMicrosecond));
            if (now < contract.PhysicalReturn!.At || now < latest?.CreatedAt)
                return null;
            latest = new(Guid.NewGuid(), versions.Count + 1, input.LandlordAmount, balance.Total - input.LandlordAmount,
                input.EvidenceReference, now);
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO "SampleProposals" ("ContractId", "Revision", "ProposalId", "OwnerId", "TenantId",
                    "LandlordAmount", "TenantAmount", "EvidenceReference", "CreatedAt")
                VALUES ({id}, {latest.Revision}, {latest.ProposalId}, {owner}, {tenant},
                    {latest.LandlordAmount}, {latest.TenantAmount}, {latest.EvidenceReference}, {now})
                """, token);
            contract.RefreshHandoverStatus(depositReady: true, finalBillingReady: true);
            tx.Enqueue(new SampleDepositProposed(id, latest.ProposalId));
        }

        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "SampleProposalRequests" ("ContractId", "RequestId", "ExpectedRevision", "Revision")
            VALUES ({id}, {input.RequestId}, {input.ExpectedRevision}, {latest.Revision})
            """, token);
        return new(latest);
    }

    private sealed record RequestRow(int ExpectedRevision, int Revision);
}
