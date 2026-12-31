using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Contracts.Persistence;

namespace Tronee.IntegrationTests.Billing;

public sealed partial class InvoicePostgresTests
{
    private static async Task CheckForeignFinalAsync(InvoiceTest test, ContractSigningSessionRow session,
        Func<Task> assertBlockedAsync)
    {
        var other = await test.OtherOwnerAsync();
        Assert.NotEqual(test.Contract, other.Contract);
        var files = await test.RowsAsync<ContractFileRow>();
        var final = Assert.Single(files, file => file.Id == session.FullySignedFileId);
        Assert.Equal(test.Contract, final.RentalContractId);
        Assert.Equal(ContractFileKind.FullySigned, final.FileKind);
        Assert.Single(files, file => file.RentalContractId == other.Contract && file.FileKind == ContractFileKind.FullySigned);

        try
        {
            await MoveFinalAsync(test.Contract, other.Contract);
            await assertBlockedAsync();
        }
        finally
        {
            await MoveFinalAsync(other.Contract, test.Contract);
        }

        async Task MoveFinalAsync(Guid from, Guid to)
        {
            Assert.Equal(1, await test.Rentals.QueryAsync(db => db.Database.ExecuteSqlAsync($"""
                UPDATE "ContractFiles" SET "RentalContractId" = {to}
                WHERE "Id" = {final.Id} AND "RentalContractId" = {from} AND "FileKind" = 'FullySigned'
                    AND length(current_schema) = 39 AND current_schema ~ '^rental_[0-9a-f]+$'
                    AND current_setting('search_path') = current_schema::text
                """)));

            var current = await test.RowsAsync<ContractFileRow>();
            var moved = Assert.Single(current, file => file.Id == final.Id);
            Assert.Equal(to, moved.RentalContractId);
            Assert.Equal(final.ToDocument(), moved.ToDocument());
            Assert.Equal(final.FileKind, moved.FileKind);
            Assert.Equal(final.ContractAppendixId, moved.ContractAppendixId);
            Assert.Equal(final.CreatedAt, moved.CreatedAt);
            Assert.Equivalent(files.Where(file => file.Id != final.Id),
                current.Where(file => file.Id != final.Id), strict: true);
            Assert.Equal(session, Assert.Single(await test.RowsAsync<ContractSigningSessionRow>(), row => row.Id == session.Id));
        }
    }
}
