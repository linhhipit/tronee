using System.Text.Json;
using Tronee.Api.Features.Payments.Persistence;
using Tronee.Api.Features.Rental.Application;

namespace Tronee.Api.Features.Rental;

internal static partial class RentalEndpoints
{
    private static async Task<IResult> OpenSampleDepositAsync(Guid id, JsonElement input, HttpContext context,
        IRentalRepository rentals, PaymentStore payments, SampleDepositFund fund, TimeProvider clock, CancellationToken token)
    {
        if (context.Request.Query.Count != 0 || input.ValueKind != JsonValueKind.Object || input.EnumerateObject().Any())
            return FrameworkProblem(400);

        var actor = ActorId(context.User);
        if (await rentals.FindTargetAsync(id, token) is not { } target)
            return NotFound();

        return await rentals.ForTargetAsync<IResult>(target, async rental =>
        {
            await rental.AcquireTargetAsync(target, token);
            await rental.LockRequestAsync(id, token);
            if (await rental.GetRequestAsync(id, token) is not { } request || request.ApplicantUserId != actor ||
                await rental.GetDepositAsync(id, token) is null)
                return NotFound();

            // OpenAsync repeats authorization and owns the reference, deposit and account lock sequence.
            if (await payments.OpenAsync(rental, actor, new(null, null, id), fund.Destination(id), fund, clock, token)
                    is not { } opening)
                return Conflict("rental_sample_checkout_unavailable", "Chưa thể mở yêu cầu thanh toán mẫu.");

            var deposit = await rental.GetDepositAsync(id, token)
                ?? throw new InvalidOperationException("Missing locked deposit.");
            return Results.Ok(new
            {
                RentalRequestId = id,
                PaymentRequestId = opening.Id,
                opening.Amount,
                Currency = "VND",
                deposit.PaymentDeadlineAt,
                SampleOnly = true,
                NextAction = "AwaitResolution"
            });
        }, token);
    }
}
