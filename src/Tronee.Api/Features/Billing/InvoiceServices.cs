namespace Tronee.Api.Features.Billing;

internal static class InvoiceServices
{
    public static void AddInvoices(this IServiceCollection services) => services.AddScoped<InvoiceQueries>();
}
