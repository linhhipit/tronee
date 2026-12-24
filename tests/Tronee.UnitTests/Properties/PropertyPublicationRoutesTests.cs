using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Tronee.Api.Features.Property;

namespace Tronee.UnitTests.Properties;

public sealed class PropertyPublicationRoutesTests
{
    [Theory]
    [InlineData("GET", "/api/properties/{propertyId:guid}/media")]
    [InlineData("POST", "/api/properties/{propertyId:guid}/media")]
    [InlineData("POST", "/api/properties/{propertyId:guid}/media/{mediaId:guid}/cover")]
    [InlineData("DELETE", "/api/properties/{propertyId:guid}/media/{mediaId:guid}")]
    [InlineData("GET", "/api/properties/{propertyId:guid}/rooms/{roomId:guid}/media")]
    [InlineData("POST", "/api/properties/{propertyId:guid}/rooms/{roomId:guid}/media")]
    [InlineData("POST", "/api/properties/{propertyId:guid}/rooms/{roomId:guid}/media/{mediaId:guid}/cover")]
    [InlineData("DELETE", "/api/properties/{propertyId:guid}/rooms/{roomId:guid}/media/{mediaId:guid}")]
    [InlineData("POST", "/api/properties/{propertyId:guid}/monthly-rent")]
    [InlineData("POST", "/api/properties/{propertyId:guid}/rooms/{roomId:guid}/pricing")]
    [InlineData("POST", "/api/properties/{propertyId:guid}/publication")]
    [InlineData("POST", "/api/properties/{propertyId:guid}/rooms/{roomId:guid}/publication")]
    [InlineData("GET", "/api/public/properties/{id:guid}")]
    [InlineData("GET", "/api/public/properties/{id:guid}/rooms/{roomId:guid}")]
    [InlineData("GET", "/api/public/listings")]
    public async Task T03_MapsListingMediaPublicationAndPublicReadRoutes(string method, string route)
    {
        var builder = WebApplication.CreateBuilder();
        builder.AddPropertyApi();
        await using var app = builder.Build();
        app.MapPropertyEndpoints();

        var endpoints = ((IEndpointRouteBuilder)app).DataSources.SelectMany(source => source.Endpoints).OfType<RouteEndpoint>();
        Assert.Contains(endpoints, endpoint =>
            endpoint.RoutePattern.RawText == route &&
            endpoint.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods.Contains(method) == true);
    }
}
