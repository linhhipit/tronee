using System.Globalization;
using System.Text.Json;

namespace Tronee.Api.Features.Contracts.Persistence;

/// <summary>
/// Turns the changes of an appendix into one row per changed term and back. Money is a decimal string, so no reader
/// loses precision. A stored value is never read under another meaning: a new shape needs a new key or version.
/// </summary>
internal static class AppendixChangeCodec
{
    private const int TransferVersion = 1;

    public static IEnumerable<ContractAppendixChangeRow> Write(ContractAppendix appendix)
    {
        var (changes, previous) = (appendix.Changes, appendix.Previous);
        if (changes.MonthlyRent is { } rent)
            yield return Row(AppendixChangeKey.MonthlyRent, Money(previous.MonthlyRent!.Value), Money(rent));
        if (changes.PaymentDay is { } day)
            yield return Row(AppendixChangeKey.PaymentDay, previous.PaymentDay, day);
        if (changes.EndDate is { } end)
            yield return Row(AppendixChangeKey.EndDate, previous.EndDate, end);
        if (changes.OccupantCount is { } occupants)
            yield return Row(AppendixChangeKey.OccupantCount, previous.OccupantCount, occupants);
        if (changes.Rules is { } rules)
            yield return Row(AppendixChangeKey.Rules, previous.Rules, rules);
        foreach (var occupant in changes.EndOccupantIds ?? [])
            yield return Row(AppendixChangeKey.Occupant, occupant, null);
        if (changes.Transfer is { } transfer)
        {
            yield return Row(AppendixChangeKey.PrimaryTenant, appendix.BeforeTenant, transfer.IncomingTenantUserId);
            yield return Row(AppendixChangeKey.TransferTerms, null, new StoredTransfer(TransferVersion,
                Money(transfer.Deposit.KeepHeldAmount), Money(transfer.Deposit.TransferToIncomingAmount),
                Money(transfer.Deposit.RefundToOutgoingAmount),
                [.. transfer.AssumedInvoices!.Select(invoice => new StoredInvoice(invoice.InvoiceId, invoice.BillingMonth, Money(invoice.Amount)))]));
        }

        ContractAppendixChangeRow Row(AppendixChangeKey key, object? old, object? value) => new()
        {
            Id = Guid.NewGuid(),
            ContractAppendixId = appendix.Id,
            ChangeKey = key,
            OldValue = old is null ? null : JsonSerializer.Serialize(old, JsonSerializerOptions.Web),
            NewValue = value is null ? null : JsonSerializer.Serialize(value, JsonSerializerOptions.Web)
        };
    }

    public static (AppendixChanges Changes, AppendixChanges Previous) Read(ContractAppendixRow appendix,
        IEnumerable<ContractAppendixChangeRow> rows)
    {
        try
        {
            return Decode(appendix, rows);
        }
        catch (Exception error) when (error is InvalidDataException or JsonException or FormatException or OverflowException)
        {
            // Keep storage failures distinct from a mismatch during Replay.
            throw new InvalidOperationException("Cannot decode the stored appendix.", new DecodeFailure(error));
        }
    }

    private sealed class DecodeFailure(Exception cause) : Exception("Invalid appendix data.", cause);

    public static bool IsUnreadable(InvalidOperationException error) => error.InnerException is DecodeFailure;

    private static (AppendixChanges Changes, AppendixChanges Previous) Decode(ContractAppendixRow appendix,
        IEnumerable<ContractAppendixChangeRow> rows)
    {
        var (changes, previous) = (new AppendixChanges(), new AppendixChanges());
        var ended = new List<Guid>();
        Guid? incoming = null;
        StoredTransfer? transfer = null;
        foreach (var row in rows)
        {
            switch (row.ChangeKey)
            {
                case AppendixChangeKey.MonthlyRent:
                    changes = changes with { MonthlyRent = Money(New<string>(row)) };
                    previous = previous with { MonthlyRent = Money(Old<string>(row)) };
                    break;
                case AppendixChangeKey.PaymentDay:
                    changes = changes with { PaymentDay = New<int>(row) };
                    previous = previous with { PaymentDay = Old<int>(row) };
                    break;
                case AppendixChangeKey.EndDate:
                    changes = changes with { EndDate = New<DateOnly>(row) };
                    previous = previous with { EndDate = Old<DateOnly>(row) };
                    break;
                case AppendixChangeKey.OccupantCount:
                    changes = changes with { OccupantCount = New<int>(row) };
                    previous = previous with { OccupantCount = Old<int>(row) };
                    break;
                case AppendixChangeKey.Rules:
                    changes = changes with { Rules = New<string>(row) };
                    previous = previous with { Rules = row.OldValue is null ? null : Old<string>(row) };
                    break;
                case AppendixChangeKey.Occupant:
                    ended.Add(Old<Guid>(row));
                    break;
                case AppendixChangeKey.PrimaryTenant when Old<Guid>(row) == appendix.TenantUserId:
                    incoming = New<Guid>(row);
                    break;
                case AppendixChangeKey.TransferTerms when New<StoredTransfer>(row) is { Version: TransferVersion } terms:
                    if (terms.KeepHeldAmount is null || terms.TransferToIncomingAmount is null ||
                        terms.RefundToOutgoingAmount is null || terms.AssumedInvoices is null ||
                        terms.AssumedInvoices.Any(invoice => invoice?.Amount is null))
                        throw Unreadable(row);
                    transfer = terms;
                    break;
                default:
                    throw Unreadable(row);
            }
        }

        // The date column exists for the queries on held places and must say the same as the signed change.
        if (changes.EndDate != appendix.NewEndDate || (incoming is null) != (transfer is null))
            throw new InvalidDataException($"The changes of appendix {appendix.Id} contradict each other.");

        ended.Sort();
        return (changes with
        {
            EndOccupantIds = ended.AsReadOnly(),
            Transfer = transfer is null ? null : new(incoming!.Value, appendix.EffectiveDate,
                new(Money(transfer.KeepHeldAmount), Money(transfer.TransferToIncomingAmount), Money(transfer.RefundToOutgoingAmount)),
                [.. transfer.AssumedInvoices.Select(invoice => invoice.InvoiceId)])
            {
                AssumedInvoices = [.. transfer.AssumedInvoices.Select(invoice =>
                    new AssumedInvoice(invoice.InvoiceId, invoice.BillingMonth, Money(invoice.Amount)))]
            }
        }, previous);
    }

    private static T New<T>(ContractAppendixChangeRow row) => Value<T>(row, row.NewValue);
    private static T Old<T>(ContractAppendixChangeRow row) => Value<T>(row, row.OldValue);

    private static T Value<T>(ContractAppendixChangeRow row, string? json) =>
        json is not null && JsonSerializer.Deserialize<T>(json, JsonSerializerOptions.Web) is { } value ? value : throw Unreadable(row);

    private static InvalidDataException Unreadable(ContractAppendixChangeRow row) =>
        new($"The {row.ChangeKey} change of appendix {row.ContractAppendixId} cannot be read.");

    private static string Money(decimal amount) => amount.ToString("0.00", CultureInfo.InvariantCulture);
    private static decimal Money(string amount) => decimal.Parse(amount, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture);

    private sealed record StoredTransfer(int Version, string KeepHeldAmount, string TransferToIncomingAmount,
        string RefundToOutgoingAmount, IReadOnlyList<StoredInvoice> AssumedInvoices);
    private sealed record StoredInvoice(Guid InvoiceId, DateOnly BillingMonth, string Amount);
}
