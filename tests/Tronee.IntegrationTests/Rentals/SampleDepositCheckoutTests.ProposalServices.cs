using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Tronee.Api.Features.Contracts;

namespace Tronee.IntegrationTests.Rentals;

public sealed partial class SampleDepositCheckoutTests
{
    private static async Task CheckProposalServicesAsync()
    {
        await CheckProposalRoutesAsync(proposals: true, confirmations: false, objections: false);
        await CheckProposalRoutesAsync(proposals: true, confirmations: true, objections: false);
        await CheckProposalRoutesAsync(proposals: true, confirmations: false, objections: true);
        await CheckProposalRoutesAsync(proposals: true, confirmations: true, objections: true);
        await CheckProposalRoutesAsync(proposals: false, confirmations: true, objections: true);
    }

    private static async Task CheckProposalRoutesAsync(bool proposals, bool confirmations, bool objections)
    {
        await using var app = ApiTests.CreateApp("Testing", configure: builder =>
        {
            if (proposals)
                builder.Services.AddScoped<ISampleProposalStore>(_ => throw new InvalidOperationException());
            if (confirmations)
                builder.Services.AddScoped<ISampleConfirmationStore>(_ => throw new InvalidOperationException());
            if (objections)
                builder.Services.AddScoped<ISampleObjectionStore>(_ => throw new InvalidOperationException());
        });
        var actual = ((IEndpointRouteBuilder)app).DataSources.SelectMany(source => source.Endpoints)
            .OfType<RouteEndpoint>()
            .Where(route => route.RoutePattern.RawText?.Contains("sample-deposit-proposals") == true)
            .SelectMany(route => route.Metadata.GetRequiredMetadata<IHttpMethodMetadata>().HttpMethods
                .Select(method => $"{method} {route.RoutePattern.RawText}"));
        if (!proposals)
        {
            Assert.Empty(actual);
            return;
        }

        var expected = new List<string>();
        foreach (var prefix in new[] { "/api/contracts", "/api/landlord/contracts" })
        {
            var collection = prefix + "/{id:guid}/sample-deposit-proposals";
            expected.Add($"GET {collection}");
            if (prefix == "/api/landlord/contracts")
                expected.Add($"POST {collection}");
            var proposal = collection + "/{proposalId:guid}";
            if (confirmations)
                expected.AddRange([$"GET {proposal}/confirmations", $"POST {proposal}/confirmations"]);
            if (confirmations && objections)
                expected.AddRange([$"GET {proposal}/objections", $"POST {proposal}/objections", $"GET {proposal}/review"]);
        }

        Assert.Equal(expected.Order(StringComparer.Ordinal), actual.Order(StringComparer.Ordinal));
    }
}
