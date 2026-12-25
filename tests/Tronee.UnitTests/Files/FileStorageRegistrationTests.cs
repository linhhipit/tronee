using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Tronee.Api.Features.Files;
using Tronee.Api.Features.Property;

namespace Tronee.UnitTests.Files;

public sealed class FileStorageRegistrationTests
{
    [Theory]
    [InlineData(false, typeof(UnavailableListingMediaStorage), typeof(UnavailablePropertyVerification))]
    [InlineData(true, null, null)]
    public void StorageReplacesTheUnavailableAdaptersOnlyWhenConfigured(bool configured, Type? media, Type? documents)
    {
        var builder = WebApplication.CreateBuilder();
        if (configured)
            builder.Configuration.AddInMemoryCollection(Values());
        builder.AddObjectStorage();
        builder.AddPropertyApi();
        Assert.Equal(media, Assert.Single(builder.Services, item => item.ServiceType == typeof(IListingMediaStorage)).ImplementationType);
        Assert.Equal(documents, Assert.Single(builder.Services, item => item.ServiceType == typeof(IPrivatePropertyStorage)).ImplementationType);
        Assert.Equal(typeof(UnavailablePropertyVerification),
            Assert.Single(builder.Services, item => item.ServiceType == typeof(IPropertyVerification)).ImplementationType);
    }

    [Fact]
    public async Task UploadsSitUnderTheProxyPrefixAndReadsDoNot()
    {
        var builder = WebApplication.CreateBuilder();
        builder.AddObjectStorage();
        builder.AddPropertyApi();
        await using var app = builder.Build();
        app.MapFileEndpoints();
        var routes = ((IEndpointRouteBuilder)app).DataSources.SelectMany(source => source.Endpoints).OfType<RouteEndpoint>()
            .Select(route => $"{route.Metadata.GetMetadata<HttpMethodMetadata>()!.HttpMethods[0]} {route.RoutePattern.RawText}")
            .Order(StringComparer.Ordinal);
        Assert.Equal(
        [
            "GET /api/admin/property-applications/{propertyId:guid}/documents/{documentId:guid}",
            "GET /api/properties/{propertyId:guid}/documents/{documentId:guid}",
            "POST /api/files/uploads/chat-attachments", "POST /api/files/uploads/listing-media", "POST /api/files/uploads/property-documents"
        ], routes);
    }

    [Fact]
    public void DefaultTransportDoesNotFollowRedirectsOrKeepCookies()
    {
        var handler = Assert.IsType<SocketsHttpHandler>(ObjectStorageTransport.CreateDefault().Handler);
        Assert.False(handler.AllowAutoRedirect);
        Assert.False(handler.UseCookies);
    }

    [Theory]
    [InlineData(HttpStatusCode.Redirect, "returned status 302")]
    [InlineData(HttpStatusCode.Forbidden, "returned status 403")]
    [InlineData(HttpStatusCode.ServiceUnavailable, "returned status 503")]
    public async Task UnexpectedStatusIsReportedWithoutTheKey(HttpStatusCode status, string reason)
    {
        var store = Store(new StubHandler(_ => Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent("key-canary") })));
        foreach (var call in (Func<Task>[])[
            () => store.GetAsync("key-canary", default), () => store.HeadAsync("key-canary", default),
            () => store.DeleteAsync("key-canary", default), () => store.CopyAsync("key-canary", "other", default),
            () => store.PutAsync("key-canary", new byte[1], "image/png", new Dictionary<string, string>(), default)])
        {
            var error = await Assert.ThrowsAsync<ObjectStorageException>(call);
            Assert.Contains(reason, error.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("canary", error.ToString(), StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task NetworkFailureAndTimeoutAreReportedWithoutTheEndpoint()
    {
        var unreachable = await Assert.ThrowsAsync<ObjectStorageException>(() =>
            Store(new StubHandler(_ => throw new HttpRequestException("account-canary"))).HeadAsync("key", default));
        Assert.DoesNotContain("canary", unreachable.ToString(), StringComparison.Ordinal);

        var stalled = new StubHandler(async token =>
        {
            await Task.Delay(Timeout.Infinite, token);
            return new();
        });
        var timeout = await Assert.ThrowsAsync<ObjectStorageException>(() => Store(stalled).HeadAsync("key", default));
        Assert.Contains("timed out", timeout.Message, StringComparison.Ordinal);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Store(stalled).HeadAsync("key", new(canceled: true)));
    }

    [Fact]
    public async Task CopyRequiresConfirmationInTheBody()
    {
        var store = Store(new StubHandler(_ => Task.FromResult(new HttpResponseMessage { Content = new StringContent("<Error/>") })));
        await Assert.ThrowsAsync<ObjectStorageException>(() => store.CopyAsync("a", "b", default));
    }

    [Theory]
    [InlineData(100, true)]
    [InlineData(101, false)]
    public async Task ReadingStopsPastTheLimit(int length, bool accepted)
    {
        var body = new CountingStream(length);
        var content = await FileUploads.ReadLimitedAsync(body, 100, default);
        Assert.Equal(accepted, content is not null);
        Assert.Equal(length, body.Consumed);

        var endless = new CountingStream(long.MaxValue);
        Assert.Null(await FileUploads.ReadLimitedAsync(endless, 100, default));
        Assert.True(endless.Consumed <= 64 * 1024);
    }

    private static S3ObjectStore Store(HttpMessageHandler handler) => new(new("https://account.example.invalid"),
        new("bucket", "key", "secret"), new(handler) { Timeout = TimeSpan.FromMilliseconds(100) }, TimeProvider.System);

    private static Dictionary<string, string?> Values() => new()
    {
        ["ObjectStorage:Endpoint"] = "https://account.example.invalid",
        ["ObjectStorage:Public:Bucket"] = "tronee-public",
        ["ObjectStorage:Public:AccessKeyId"] = "synthetic1",
        ["ObjectStorage:Public:SecretAccessKey"] = "synthetic2",
        ["ObjectStorage:Public:BaseUrl"] = "https://images.example.invalid",
        ["ObjectStorage:Private:Bucket"] = "tronee-private",
        ["ObjectStorage:Private:AccessKeyId"] = "synthetic3",
        ["ObjectStorage:Private:SecretAccessKey"] = "synthetic4"
    };

    private sealed class StubHandler(Func<CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) => respond(token);
    }

    private sealed class CountingStream(long length) : Stream
    {
        public long Consumed { get; private set; }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count)
        {
            var read = (int)Math.Min(count, length - Consumed);
            Consumed += read;
            return read;
        }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
