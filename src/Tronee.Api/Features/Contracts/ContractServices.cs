using Tronee.Api.Features.Contracts.Persistence;

namespace Tronee.Api.Features.Contracts;

internal static class ContractServices
{
    // Storage and reads only. Signing, appendices, handover and occupants stay unregistered until a deposit can be held
    // and a signing provider is chosen, so nothing in the application can change a contract.
    public static void AddContracts(this IServiceCollection services)
    {
        services.AddScoped<IContractStore, PostgresContractStore>();
        services.AddScoped<ContractTransactions>();
        services.AddScoped<ContractQueries>();
    }
}
