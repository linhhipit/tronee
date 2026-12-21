using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Tronee.Api.Features.Property;

namespace Tronee.UnitTests.Properties;

public sealed class PropertyPublicationRoutesTests
{
    [Theory]
    [InlineData("/api/properties/{propertyId:guid}/publication")]
    [InlineData("/api/properties/{propertyId:guid}/rooms/{roomId:guid}/publication")]
    [InlineData("/api/public/properties/{propertyId:guid}/rooms/{roomId:guid}")]
    public async Task Q04_LeavesPublicationRoutesToListing(string route)
    {
        var builder = WebApplication.CreateBuilder();
        builder.AddPropertyApi();
        await using var app = builder.Build();
        app.MapPropertyEndpoints();

        var endpoints = ((IEndpointRouteBuilder)app).DataSources.SelectMany(source => source.Endpoints);
        Assert.DoesNotContain(endpoints.OfType<RouteEndpoint>(), endpoint => endpoint.RoutePattern.RawText == route);
    }
}
