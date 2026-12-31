using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Tronee.Api.Features.Contracts;
using Tronee.Api.Features.Identity;

namespace Tronee.IntegrationTests.Contracts;

public sealed partial class ContractPostgresTests
{
    [Fact]
    public async Task Q16_ReadsAreAlwaysMappedButWritesRequireTestingAndExplicitRegistration()
    {
        await AssertRoutesAsync("Testing", register: false, expectWrites: false);
        await AssertRoutesAsync("Development", register: true, expectWrites: false);
        await AssertRoutesAsync("Production", register: true, expectWrites: false);
        await AssertRoutesAsync("Testing", register: true, expectWrites: true);

        static async Task AssertRoutesAsync(string environment, bool register, bool expectWrites)
        {
            await using var app = ApiTests.CreateApp(environment, configure: builder =>
            {
                if (register)
                    builder.Services.AddScoped<ContractEarlyEndService>();
            });
            var routes = ((IEndpointRouteBuilder)app).DataSources.SelectMany(source => source.Endpoints)
                .OfType<RouteEndpoint>()
                .Where(route => route.RoutePattern.RawText?.Contains("early-ends", StringComparison.OrdinalIgnoreCase) == true)
                .ToList();

            AssertSide("/api/contracts/{id:guid}/early-ends", IdentityPolicies.Tenant);
            AssertSide("/api/landlord/contracts/{id:guid}/early-ends", IdentityPolicies.Landlord);
            Assert.Empty(routes);

            void AssertSide(string path, string policy)
            {
                var proposal = path + "/{proposalId:guid}";
                AssertRoute("GET", proposal, policy);
                if (!expectWrites)
                    return;

                AssertRoute("POST", path, policy);
                AssertRoute("POST", proposal + "/confirm", policy);
                AssertRoute("POST", proposal + "/decline", policy);
            }

            void AssertRoute(string method, string path, string policy)
            {
                var route = Assert.Single(routes, candidate => candidate.RoutePattern.RawText == path);
                routes.Remove(route);
                Assert.Equal(method, Assert.Single(route.Metadata.GetRequiredMetadata<IHttpMethodMetadata>().HttpMethods));
                Assert.Equal(policy, Assert.Single(route.Metadata.GetOrderedMetadata<IAuthorizeData>()).Policy);
                Assert.Null(route.Metadata.GetMetadata<IAllowAnonymous>());
                if (method == "POST")
                {
                    Assert.Equal(IdentityAuthentication.WriteRateLimit,
                        route.Metadata.GetRequiredMetadata<EnableRateLimitingAttribute>().PolicyName);
                    Assert.Null(route.Metadata.GetMetadata<DisableRateLimitingAttribute>());
                }
            }
        }
    }
}
