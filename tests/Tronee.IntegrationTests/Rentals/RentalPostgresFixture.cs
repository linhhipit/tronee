using System.Data.Common;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using Tronee.Api.Features.Auth.Persistence;
using Tronee.Api.Features.Files;
using Tronee.Api.Features.Files.Domain;
using Tronee.Api.Features.Identity;
using Tronee.Api.Features.Kyc;
using Tronee.Api.Features.Property;
using Tronee.Api.Features.Property.Domain;
using Tronee.Api.Features.Rental;
using Tronee.Api.Infrastructure;
using Tronee.IntegrationTests.Files;

namespace Tronee.IntegrationTests.Rentals;

/// <summary>The real API on an isolated PostgreSQL schema, with a clock and a pause point that tests control.</summary>
internal sealed class RentalPostgresFixture : IAsyncDisposable
{
    private const string Passphrase = "Cụm từ kiểm thử tổng hợp 2027";
    private readonly NpgsqlConnection control;
    private readonly string schema;
    private readonly List<WebApplication> apps = [];
    private readonly PauseInterceptor pauses = new();
    private readonly Dictionary<string, string?> settings;
    private readonly FakeS3Server? storage;
    private HttpClient client = null!;

    private RentalPostgresFixture(NpgsqlConnection control, string schema, string connection, FakeS3Server? storage)
    {
        this.storage = storage;
        this.control = control;
        this.schema = schema;
        settings = new()
        {
            ["ConnectionStrings:Postgres"] = new NpgsqlConnectionStringBuilder(connection) { SearchPath = schema }.ConnectionString,
            ["Identity:SigningKey"] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)),
            ["Kyc:Mode"] = "Simulated"
        };
        if (storage is null)
            return;
        settings["ObjectStorage:Endpoint"] = $"https://{FakeS3Server.Host}";
        settings["ObjectStorage:Public:BaseUrl"] = "https://images.example.invalid";
        foreach (var (section, bucket) in new[] { ("Public", FakeS3Server.PublicBucket), ("Private", FakeS3Server.PrivateBucket) })
        {
            settings[$"ObjectStorage:{section}:Bucket"] = bucket;
            settings[$"ObjectStorage:{section}:AccessKeyId"] = FakeS3Server.Credentials[bucket].Id;
            settings[$"ObjectStorage:{section}:SecretAccessKey"] = FakeS3Server.Credentials[bucket].Secret;
        }
    }

    public TestClock Clock { get; } = new();
    public Guid Template { get; } = Guid.NewGuid();
    public DateOnly Start => DateOnly.FromDateTime(Clock.Now.ToOffset(TimeSpan.FromHours(7)).DateTime).AddDays(10);

    public static async Task<RentalPostgresFixture> StartAsync(FakeS3Server? storage = null, bool kyc = true,
        Action<IServiceCollection>? configure = null, bool loopback = false)
    {
        var connection = Environment.GetEnvironmentVariable("TroneeFixtures__IdentityPostgres") ??
            throw new InvalidOperationException("Cần PostgreSQL Testing cô lập.");
        var control = new NpgsqlConnection(connection);
        RentalPostgresFixture? fixture = null;
        try
        {
            await control.OpenAsync();
            Assert.Equal(17, control.PostgreSqlVersion.Major);
            fixture = new RentalPostgresFixture(control, $"rental_{Guid.NewGuid():N}", connection, storage);
            if (!kyc)
                fixture.settings.Remove("Kyc:Mode");
            await fixture.ExecuteAsync($"""CREATE SCHEMA "{fixture.schema}" """);
            var app = fixture.CreateApp(configure, loopback);
            await using (var scope = app.Services.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<TroneeDbContext>();
                await db.Database.MigrateAsync();
                db.Add(new ProvinceRow { Code = "TEST", Name = "Tỉnh mẫu", IsActive = true });
                db.Add(new WardRow { Code = "TEST1", ProvinceCode = "TEST", Name = "Xã mẫu", IsActive = true });
                db.Add(new ContractTemplateRow { Id = fixture.Template, Name = "Mẫu tổng hợp", TemplateObjectKey = "fixtures/template", IsActive = true });
                await db.SaveChangesAsync();
            }
            await app.StartAsync();
            fixture.client = loopback ? CreateLoopbackClient(app) : app.GetTestClient();
            return fixture;
        }
        catch
        {
            if (fixture is null)
                await control.DisposeAsync();
            else
                await fixture.DisposeAsync();
            throw;
        }
    }

    /// <summary>Another process of the same release on the same database.</summary>
    public WebApplication CreateApp(Action<IServiceCollection>? configure = null) =>
        CreateApp(configure, loopback: false);

    private WebApplication CreateApp(Action<IServiceCollection>? configure, bool loopback)
    {
        void ConfigureServices(WebApplicationBuilder builder)
        {
            // Preserve warnings and errors without streaming every query on each fixture restart.
            builder.Logging.AddFilter("Microsoft.EntityFrameworkCore.Database.Command", LogLevel.Warning);
            if (storage is not null)
                builder.Services.AddSingleton(new ObjectStorageTransport(storage.CreateHandler()));
            builder.Services.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
            builder.Services.AddSingleton<TimeProvider>(Clock);
            builder.Services.AddDbContext<TroneeDbContext>(options => options.AddInterceptors(pauses));
            if (configure is not null)
                builder.Host.ConfigureContainer<IServiceCollection>((_, services) => configure(services));
        }

        var app = loopback
            ? Program.CreateApplication(["--environment", "Testing"], builder =>
            {
                builder.Configuration.Sources.Clear();
                builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConnectionStrings:Redis"] = "127.0.0.1",
                    ["Smtp:Host"] = "mailpit-testing"
                });
                builder.Configuration.AddInMemoryCollection(settings);
                builder.Logging.AddFilter("Microsoft.Hosting.Lifetime", LogLevel.Warning);
                builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
                ConfigureServices(builder);
            })
            : ApiTests.CreateApp(overrides: settings, configure: ConfigureServices);
        apps.Add(app);
        return app;
    }

    public HttpClient NewTestClient() => apps[0].GetTestClient();

    public HttpClient NewLoopbackClient() => CreateLoopbackClient(Assert.Single(apps));

    private static HttpClient CreateLoopbackClient(WebApplication app)
    {
        var server = app.Services.GetRequiredService<IServer>();
        Assert.IsNotType<TestServer>(server);
        var addresses = server.Features.Get<IServerAddressesFeature>();
        if (!Uri.TryCreate(addresses?.Addresses.SingleOrDefault(), UriKind.Absolute, out var address) ||
            address.Scheme != Uri.UriSchemeHttp || address.Host != IPAddress.Loopback.ToString() || address.Port <= 0)
            throw new InvalidOperationException("Cần một địa chỉ HTTP loopback của fixture.");

        return new HttpClient(new HttpClientHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
            UseCookies = false
        })
        { BaseAddress = address };
    }

    public Task<int> SweepAsync(WebApplication? app = null) =>
        (app ?? apps[0]).Services.GetRequiredService<RentalExpiry>().SweepAsync(CancellationToken.None);

    public async Task<T> QueryAsync<T>(Func<TroneeDbContext, Task<T>> query)
    {
        await using var scope = apps[0].Services.CreateAsyncScope();
        return await query(scope.ServiceProvider.GetRequiredService<TroneeDbContext>());
    }

    public async Task<T> ServiceAsync<TService, T>(Func<TService, Task<T>> use) where TService : notnull
    {
        await using var scope = apps[0].Services.CreateAsyncScope();
        return await use(scope.ServiceProvider.GetRequiredService<TService>());
    }

    public Task ExecuteTableAsync(string table, string action) => ExecuteAsync($"""ALTER TABLE "{schema}"."{table}" {action}""");

    public Task ExecuteTableUpdateAsync(string table, string change) => ExecuteAsync($"""UPDATE "{schema}"."{table}" SET {change}""");

    public async Task<Account> AccountAsync(string role = AuthRoles.Tenant, bool verified = true, string displayName = "Khách mẫu")
    {
        var id = Guid.NewGuid();
        var email = $"{id:N}@example.invalid";
        await using (var scope = apps[0].Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TroneeDbContext>();
            db.Add(new AuthUser
            {
                Id = id,
                Role = role,
                Email = email,
                NormalizedEmail = email.ToUpperInvariant(),
                DisplayName = displayName,
                PasswordHash = scope.ServiceProvider.GetRequiredService<IdentityPasswords>().Hash(Passphrase),
                CreatedAt = Clock.Now,
                VerifiedAt = Clock.Now
            });
            if (verified)
            {
                var fingerprint = RandomNumberGenerator.GetBytes(32);
                db.Add(new IdentityDocumentClaimRow { DocumentFingerprint = fingerprint, UserId = id, ClaimedAt = Clock.Now });
                db.Add(new UserIdentityRow
                {
                    UserId = id,
                    Provider = KycOptions.SimulatedProvider,
                    ProviderReference = $"fixture-{id:N}",
                    LegalName = $"Tên pháp lý {id:N}",
                    DocumentType = "CCCD",
                    IssuingCountry = "VN",
                    DocumentNumberCiphertext = [1],
                    DocumentEncryptionKeyId = "fixture",
                    DocumentFingerprint = fingerprint,
                    DocumentExpiresOn = Start.AddYears(1),
                    VerifiedAt = Clock.Now
                });
            }
            await db.SaveChangesAsync();
        }
        return new(id, email, await LoginAsync(email));
    }

    public async Task<string> LoginAtAsync(Account account, DateTimeOffset instant)
    {
        Clock.Now = instant.ToUniversalTime();
        var options = apps[0].Services.GetRequiredService<IOptionsMonitor<JwtBearerOptions>>();
        options.Get(JwtBearerDefaults.AuthenticationScheme).TokenValidationParameters.LifetimeValidator =
            (from, until, _, _) => from <= Clock.Now && Clock.Now < until;
        return await LoginAsync(account.Email);
    }

    private async Task<string> LoginAsync(string email)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/auth/login")
        {
            Content = JsonContent.Create(new { Email = email, Password = Passphrase })
        };
        request.Headers.Add(IdentityEndpoints.SessionHeader, "1");
        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("accessToken").GetString()!;
    }

    /// <summary>A published rooming house with one public room priced per occupant, or a published whole house.</summary>
    public async Task<Place> PlaceAsync(Account owner, bool whole = false)
    {
        var (propertyId, evidenceId) = (Guid.NewGuid(), Guid.NewGuid());
        Guid? roomId = whole ? null : Guid.NewGuid();
        await QueryAsync(async db =>
        {
            db.Add(new PropertyRow
            {
                Id = propertyId,
                OwnerUserId = owner.Id,
                PropertyTypeCode = whole ? "ENTIRE_HOUSE" : "ROOMING_HOUSE",
                Name = "Nhà mẫu",
                Description = "Mô tả tổng hợp",
                RulesText = "Giữ yên tĩnh.",
                AddressLine = "Địa chỉ mẫu",
                WardCode = "TEST1",
                Latitude = 10.5m,
                Longitude = 106.5m,
                ReviewedByAdminId = owner.Id,
                ReviewedAt = Clock.Now,
                Status = PropertyStatus.Published,
                MonthlyRent = whole ? 9_000_000m : null,
                CreatedAt = Clock.Now,
                UpdatedAt = Clock.Now
            });
            await db.SaveChangesAsync();
            db.Add(new PropertyEvidenceRow { Id = evidenceId, RentalPropertyId = propertyId, ApplicantCapacity = "Owner" });
            await db.SaveChangesAsync();
            db.Add(new PropertyApplicationRow
            {
                RentalPropertyId = propertyId,
                OwnerUserId = owner.Id,
                Submission = PropertyReviewSubmission.AdditionalProperty,
                EvidenceId = evidenceId
            });
            db.Add(new PropertyPolicyRow
            {
                RentalPropertyId = propertyId,
                MinRentalMonths = 1,
                MaxRentalMonths = 12,
                DepositMode = RentalDepositMode.ByRentMonths,
                DepositMonths = 2,
                PaymentDay = 5,
                ContractTemplateId = Template
            });
            db.Add(Cover(propertyId, null));
            if (roomId is { } id)
            {
                db.Add(new RoomRow
                {
                    Id = id,
                    RentalPropertyId = propertyId,
                    RoomNumber = "101",
                    Floor = 1,
                    AreaM2 = 20,
                    MaxOccupants = 2,
                    PricingMode = RoomDraftCreation.PricingMode.ByOccupancy,
                    IsPublished = true,
                    CreatedAt = Clock.Now,
                    UpdatedAt = Clock.Now,
                    PriceTiers = [new() { RoomId = id, OccupantCount = 1, MonthlyRent = 3_000_000m },
                        new() { RoomId = id, OccupantCount = 2, MonthlyRent = 4_000_000m }]
                });
                db.Add(Cover(null, id));
            }
            return await db.SaveChangesAsync();
        });
        return new(propertyId, roomId);

        static ListingMediaRow Cover(Guid? property, Guid? room) => new()
        {
            Id = Guid.NewGuid(),
            RentalPropertyId = property,
            RoomId = room,
            ObjectKey = $"fixtures/{Guid.NewGuid():N}.jpg",
            MediaType = ListingMediaType.Image,
            IsCover = true
        };
    }

    public object Request(Place place, int startAfterDays = 0, int months = 3, int occupants = 2, decimal? rent = null) => new
    {
        PropertyId = place.RoomId is null ? place.PropertyId : (Guid?)null,
        place.RoomId,
        StartDate = Start.AddDays(startAfterDays),
        EndDate = Start.AddDays(startAfterDays).AddMonths(months),
        Occupants = occupants,
        SeenTerms = Seen(rent ?? (place.RoomId is null ? 9_000_000m : occupants == 1 ? 3_000_000m : 4_000_000m))
    };

    private static object Seen(decimal rent) =>
        new { MonthlyRent = rent, DepositAmount = rent * 2, PaymentDay = 5, RulesText = "Giữ yên tĩnh." };

    public async Task<Guid> SendRequestAsync(Account tenant, Place place, int startAfterDays = 0)
    {
        using var response = await SendAsync("/api/rental-requests", tenant.Token, Request(place, startAfterDays));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
    }

    public Task<HttpResponseMessage> AcceptAsync(Account landlord, Guid id) =>
        SendAsync($"/api/landlord/rental-requests/{id}/accept", landlord.Token, new { });

    public async Task<HttpResponseMessage> AcceptWithoutBodyAsync(Account landlord, Guid id)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/landlord/rental-requests/{id}/accept");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", landlord.Token);
        return await client.SendAsync(request);
    }

    public Task<HttpResponseMessage> WithdrawAsync(Account tenant, Guid id) =>
        SendAsync($"/api/rental-requests/{id}/withdraw", tenant.Token, new { });

    public async Task<HttpResponseMessage> SendAsync(string path, string? bearer = null, object? body = null)
    {
        using var request = new HttpRequestMessage(body is null ? HttpMethod.Get : HttpMethod.Post, path);
        if (body is not null)
            request.Content = JsonContent.Create(body);
        if (bearer is not null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        return await client.SendAsync(request);
    }

    public async Task<JsonElement> ReadAsync(string path, string bearer)
    {
        using var response = await SendAsync(path, bearer);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    /// <summary>Counts the statements that the API sends while nothing else runs.</summary>
    public async Task<(int Count, T Result)> CountStatementsAsync<T>(Func<Task<T>> operation)
    {
        var before = pauses.Statements;
        var result = await operation();
        return (pauses.Statements - before, result);
    }

    /// <summary>Commits a change after authentication but before the first repeatable-read statement.</summary>
    public async Task<HttpResponseMessage> BeforeSnapshotAsync(Func<Task<HttpResponseMessage>> send, Func<Task> change)
    {
        var (reached, release) = pauses.Arm(command => command.Transaction?.IsolationLevel == System.Data.IsolationLevel.RepeatableRead);
        var request = send();
        try
        {
            Assert.Same(reached, await Task.WhenAny(reached, request).WaitAsync(TimeSpan.FromSeconds(15)));
            await change();
        }
        catch
        {
            release.TrySetResult();
            (await request.WaitAsync(TimeSpan.FromSeconds(15))).Dispose();
            throw;
        }
        release.SetResult();
        return await request.WaitAsync(TimeSpan.FromSeconds(15));
    }

    /// <summary>Stops the first operation at a statement, inside its transaction, until the second one waits for its lock.</summary>
    public async Task<(T1 First, T2 Second)> RaceAsync<T1, T2>(string pauseAt, Func<Task<T1>> first, Func<Task<T2>> second)
    {
        var (reached, release) = pauses.Arm(command => command.CommandText.Contains(pauseAt, StringComparison.Ordinal));
        try
        {
            var firstTask = first();
            var completed = await Task.WhenAny(reached, firstTask).WaitAsync(TimeSpan.FromSeconds(15));
            Assert.Same(reached, completed);
            var secondTask = second();
            await WaitForLockWaiterAsync(await reached);
            release.SetResult();
            return (await firstTask, await secondTask);
        }
        finally
        {
            release.TrySetResult();
        }
    }

    private async Task WaitForLockWaiterAsync(int blocker)
    {
        for (var attempt = 0; attempt < 1000; attempt++)
        {
            await using var command = new NpgsqlCommand("""
                SELECT EXISTS (SELECT 1 FROM pg_stat_activity
                    WHERE datname = current_database() AND wait_event_type = 'Lock' AND @blocker = ANY(pg_blocking_pids(pid)))
                """, control);
            command.Parameters.AddWithValue("blocker", blocker);
            if (await command.ExecuteScalarAsync() is true)
                return;
            await Task.Delay(10);
        }
        throw new TimeoutException("The second operation did not wait for the first one.");
    }

    private async Task ExecuteAsync(string sql)
    {
        await using var command = new NpgsqlCommand(sql, control);
        await command.ExecuteNonQueryAsync();
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            client?.Dispose();
            foreach (var app in apps)
                await app.DisposeAsync();
            await ExecuteAsync($"""DROP SCHEMA IF EXISTS "{schema}" CASCADE""");
        }
        finally
        {
            await control.DisposeAsync();
        }
    }

    internal sealed record Account(Guid Id, string Email, string Token);
    internal sealed record Place(Guid PropertyId, Guid? RoomId);

    internal sealed class TestClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class PauseInterceptor : DbCommandInterceptor
    {
        private Func<DbCommand, bool>? marker;
        private int statements;
        private TaskCompletionSource<int> reached = new();
        private TaskCompletionSource release = new();

        public int Statements => Volatile.Read(ref statements);

        public (Task<int> Reached, TaskCompletionSource Release) Arm(Func<DbCommand, bool> match)
        {
            reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
            release = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Volatile.Write(ref marker, match);
            return (reached.Task, release);
        }

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            await PauseAsync(command);
            return result;
        }

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            await PauseAsync(command);
            return result;
        }

        private async Task PauseAsync(DbCommand command)
        {
            Interlocked.Increment(ref statements);
            if (Volatile.Read(ref marker) is not { } match || !match(command) ||
                !ReferenceEquals(Interlocked.CompareExchange(ref marker, null, match), match))
                return;
            reached.TrySetResult(((NpgsqlConnection)command.Connection!).ProcessID);
            await release.Task.WaitAsync(TimeSpan.FromSeconds(20));
        }
    }
}
