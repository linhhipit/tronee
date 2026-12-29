using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Tronee.Api.Features.Billing;
using Tronee.Api.Features.Identity;

namespace Tronee.IntegrationTests.Billing;

public sealed partial class InvoicePostgresTests
{
    [Fact]
    public async Task SampleInvoiceQrRequiresTestingAndAnExplicitRegister()
    {
        Assert.Empty(await RoutesAsync("Testing"));
        Assert.Empty(await RoutesAsync("Testing", cash: true));
        Assert.Empty(await RoutesAsync("Development", qr: true));
        Assert.Empty(await RoutesAsync("Production", qr: true));

        var route = Assert.Single(await RoutesAsync("Testing", qr: true));
        Assert.Equal("/api/invoices/{id:guid}/sample-qr", route.RoutePattern.RawText);
        Assert.Equal("POST", Assert.Single(route.Metadata.GetRequiredMetadata<IHttpMethodMetadata>().HttpMethods));
        Assert.Equal(IdentityPolicies.Tenant, Assert.Single(route.Metadata.GetOrderedMetadata<IAuthorizeData>()).Policy);
        Assert.Null(route.Metadata.GetMetadata<IAllowAnonymous>());

        static async Task<RouteEndpoint[]> RoutesAsync(string environment, bool qr = false, bool cash = false)
        {
            await using var app = ApiTests.CreateApp(environment, configure: builder =>
            {
                if (qr)
                    builder.Services.AddScoped<ISampleInvoiceQr>(_ => throw new InvalidOperationException());
                if (cash)
                    builder.Services.AddScoped<ISampleCashRegister>(_ => throw new InvalidOperationException());
            });
            return ((IEndpointRouteBuilder)app).DataSources.SelectMany(source => source.Endpoints)
                .OfType<RouteEndpoint>()
                .Where(route => route.RoutePattern.RawText?.Contains("sample-qr", StringComparison.OrdinalIgnoreCase) == true)
                .ToArray();
        }
    }
}
