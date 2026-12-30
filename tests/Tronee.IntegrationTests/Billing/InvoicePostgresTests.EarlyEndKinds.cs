using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Contracts.Persistence;

namespace Tronee.IntegrationTests.Billing;

public sealed partial class InvoicePostgresTests
{
    private static async Task CheckDocumentKindsAsync(
        InvoiceTest test, ContractSigningSessionRow session, Func<Task> assertBlockedAsync)
    {
        var files = await test.RowsAsync<ContractFileRow>();
        var original = Assert.Single(files, file => file.Id == session.SigningOriginalFileId);
        var final = Assert.Single(files, file => file.Id == session.FullySignedFileId);
        Assert.Equal(ContractFileKind.SigningOriginal, original.FileKind);
        Assert.Equal(ContractFileKind.FullySigned, final.FileKind);
        AssertFiles(files);

        await CheckAsync(original, ContractFileKind.FullySigned);
        await CheckAsync(final, ContractFileKind.SigningOriginal);

        async Task CheckAsync(ContractFileRow file, ContractFileKind wrongKind)
        {
            try
            {
                await SetKindAsync(file, file.FileKind, wrongKind);
                AssertFiles(await test.RowsAsync<ContractFileRow>(), (file.Id, wrongKind));
                await assertBlockedAsync();
            }
            finally
            {
                await SetKindAsync(file, wrongKind, file.FileKind);
                AssertFiles(await test.RowsAsync<ContractFileRow>());
            }
        }

        void AssertFiles(List<ContractFileRow> rows, (Guid Id, ContractFileKind Kind)? change = null)
        {
            foreach (var expected in new[] { original, final })
            {
                var actual = Assert.Single(rows, row => row.Id == expected.Id);
                Assert.Equal(test.Contract, actual.RentalContractId);
                Assert.Null(actual.ContractAppendixId);
                Assert.Equal(expected.ObjectKey, actual.ObjectKey);
                Assert.Equal(expected.Sha256Hash, actual.Sha256Hash);
                Assert.Equal(expected.CreatedAt, actual.CreatedAt);
                Assert.Equal(change is { } edit && edit.Id == expected.Id ? edit.Kind : expected.FileKind, actual.FileKind);
            }
        }

        async Task SetKindAsync(ContractFileRow file, ContractFileKind from, ContractFileKind to) =>
            Assert.Equal(1, await test.Rentals.QueryAsync(db => db.Database.ExecuteSqlAsync($"""
                UPDATE "ContractFiles" SET "FileKind" = {to.ToString()}
                WHERE "Id" = {file.Id} AND "RentalContractId" = {test.Contract} AND "ContractAppendixId" IS NULL
                    AND "FileKind" = {from.ToString()} AND "ObjectKey" = {file.ObjectKey} AND "Sha256Hash" = {file.Sha256Hash}
                    AND length(current_schema) = 39 AND current_schema ~ '^rental_[0-9a-f]+$'
                    AND current_setting('search_path') = current_schema::text
                """)));
    }
}
