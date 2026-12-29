using System.Diagnostics;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Routing;
using Npgsql;
using Tronee.Api.Features.Billing;
using Tronee.Api.Features.Communication.Chat;
using Tronee.Api.Features.Communication.Notifications;
using Tronee.Api.Features.Communication.Support;
using Tronee.Api.Features.Contracts;
using Tronee.Api.Features.Files;
using Tronee.Api.Features.Identity;
using Tronee.Api.Features.Kyc;
using Tronee.Api.Features.Payments.Persistence;
using Tronee.Api.Features.Property;
using Tronee.Api.Features.Property.Catalog;
using Tronee.Api.Features.Rental;
using Tronee.Api.Features.Rental.Application;
using Tronee.Api.Features.WorkItems;
using Tronee.Api.Infrastructure;
using Tronee.Api.Infrastructure.Composition;
using Tronee.Api.Infrastructure.MigrationRunner;
using Tronee.Api.Technical;

public static class Program
{
    public static async Task Main(string[] args)
    {
        if (AdminOperatorCommands.Handles(args))
        {
            await AdminOperatorCommands.RunAsync(WebApplication.CreateBuilder([]).Configuration, args);
            return;
        }

        if (args is ["--migrate-database"])
        {
            await ApplyMigrations.RunAsync(WebApplication.CreateBuilder([]).Configuration);
            return;
        }

        if (args is [ImportAdministrativeUnits.Command, ..])
        {
            await ImportAdministrativeUnits.RunAsync(WebApplication.CreateBuilder([]).Configuration, args[1..]);
            return;
        }

        if (args is [CreateDemoContractTemplate.Command, ..])
        {
            await CreateDemoContractTemplate.RunAsync(WebApplication.CreateBuilder([]).Configuration, args[1..]);
            return;
        }

        if (args is [CreateBillingServiceTypes.Command, ..])
        {
            await CreateBillingServiceTypes.RunAsync(WebApplication.CreateBuilder([]).Configuration, args[1..]);
            return;
        }

        if (args is [CreateAmenities.Command, ..])
        {
            await CreateAmenities.RunAsync(WebApplication.CreateBuilder([]).Configuration, args[1..]);
            return;
        }

        await CreateApplication(args).RunAsync();
    }

    internal static WebApplication CreateApplication(string[] args, Action<WebApplicationBuilder>? configureBuilder = null)
    {
        var builder = WebApplication.CreateBuilder(args);
        // The framework switch installs forwarding without this application's peer allowlist.
        if (builder.Configuration.GetValue<bool>("ForwardedHeaders_Enabled"))
        {
            throw new InvalidOperationException(
                "Configure trusted peers with ForwardedHeaders instead of ASPNETCORE_FORWARDEDHEADERS_ENABLED.");
        }

        configureBuilder?.Invoke(builder);
        var postgres = InfrastructureSettings.Postgres(builder.Configuration.GetConnectionString("Postgres"));
        var redis = InfrastructureSettings.Redis(builder.Configuration.GetConnectionString("Redis"));
        var smtp = InfrastructureSettings.Smtp(builder.Configuration.GetSection("Smtp"));
        var allowedOrigins = InfrastructureSettings.CorsOrigins(builder.Configuration.GetSection("Cors:AllowedOrigins"));
        var forwarding = InfrastructureSettings.TrustedForwarding(builder.Configuration.GetSection("ForwardedHeaders"));

        builder.Logging.ClearProviders();
        builder.Logging.AddJsonConsole(options =>
        {
            options.IncludeScopes = true;
            options.UseUtcTimestamp = true;
            options.TimestampFormat = "O";
        });
        builder.Logging.AddFilter("Microsoft.AspNetCore.Hosting.Diagnostics", LogLevel.Warning);

        builder.WebHost.ConfigureKestrel(options => options.AddServerHeader = false);
        builder.Services.Configure<HostOptions>(options => options.ShutdownTimeout = TimeSpan.FromSeconds(15));
        builder.Services.AddSingleton(smtp);
        builder.Services.AddSingleton(_ => NpgsqlDataSource.Create(postgres.ConnectionString));
        builder.Services.AddDbContext<TroneeDbContext>((services, options) =>
            TroneeDbContext.ConfigurePostgres(options, services.GetRequiredService<NpgsqlDataSource>()));
        builder.Services.AddSingleton(_ => new RedisConnection(redis));

        builder.Services.AddCors(options => options.AddDefaultPolicy(policy =>
        {
            if (allowedOrigins.Length > 0)
            {
                policy.WithOrigins(allowedOrigins).WithMethods("GET", "POST").AllowAnyHeader().AllowCredentials();
            }
        }));
        builder.Services.AddProblemDetails(options => options.CustomizeProblemDetails = context =>
            context.ProblemDetails.Extensions["traceId"] = RequestTrace.Id(context.HttpContext));
        builder.Services.AddExceptionHandler<ApiExceptionHandler>();
        builder.Services.AddSingleton<HealthProbeMetrics>();
        builder.Services.AddHealthChecks()
            .AddCheck<PostgresHealthCheck>("postgres", tags: [HealthEndpoints.ReadyTag], timeout: HealthEndpoints.ProbeTimeout)
            .AddCheck<RedisHealthCheck>("redis", tags: [HealthEndpoints.ReadyTag], timeout: HealthEndpoints.ProbeTimeout);
        builder.Services.AddOpenApi();
        builder.AddIdentityApi();
        builder.Services.AddNotificationRuntime(builder.Environment, builder.Configuration);
        builder.AddObjectStorage();
        builder.AddKycApi();
        builder.AddPropertyApi();
        builder.AddRentalApi();
        builder.Services.AddContracts();
        builder.Services.AddScoped<IDepositPaymentSignals, DepositPaymentSignals>();
        builder.Services.AddScoped<IInvoicePaymentSource, InvoicePaymentSource>();
        builder.Services.AddScoped<IInvoiceReconciliation, InvoiceReconciliation>();
        builder.Services.AddInvoices();
        builder.Services.AddScoped<IWorkItemSource, InvoiceWorkItems>();
        builder.AddChatApi();
        builder.AddSupportApi();
        builder.AddWorkItemsApi();

        var validatePayments = builder.Services.AddPaymentStoreWithClosedIntake();
        var app = builder.Build();
        try
        {
            validatePayments();
        }
        catch
        {
            ((IDisposable)app).Dispose();
            throw;
        }

        if (forwarding is not null)
        {
            app.UseForwardedHeaders(forwarding);
        }

        app.UseRouting();
        app.Use(async (context, next) =>
        {
            var traceId = RequestTrace.Id(context);
            var route = (context.GetEndpoint() as RouteEndpoint)?.RoutePattern.RawText ?? "(unmatched)";
            using var scope = app.Logger.BeginScope(new Dictionary<string, object> { ["TraceId"] = traceId });
            context.Response.OnStarting(() =>
            {
                context.Response.Headers["X-Trace-Id"] = traceId;
                context.Response.Headers["X-Content-Type-Options"] = "nosniff";
                if (RentalEndpoints.OwnsPath(context.Request.Path))
                    context.Response.Headers.CacheControl = "private, no-store";
                else if (context.Request.Path.StartsWithSegments(NotificationEndpoints.Path) ||
                    context.Request.Path.StartsWithSegments(ChatEndpoints.Path) ||
                    context.Request.Path.StartsWithSegments(AdminBillingServiceTypes.Path) ||
                    SupportEndpoints.OwnsPath(context.Request.Path) ||
                    KycEndpoints.OwnsPath(context.Request.Path) ||
                    ContractEndpoints.OwnsPath(context.Request.Path) ||
                    WorkItemEndpoints.OwnsPath(context.Request.Path) ||
                    InvoiceEndpoints.OwnsPath(context.Request.Path))
                    context.Response.Headers.CacheControl = "no-store";
                return Task.CompletedTask;
            });
            var started = Stopwatch.GetTimestamp();
            try
            {
                await next(context);
            }
            finally
            {
                app.Logger.LogInformation("HTTP route {Route} completed with {StatusCode} in {ElapsedMs} ms",
                    route, context.Response.StatusCode, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            }
        });

        app.UseExceptionHandler(new ExceptionHandlerOptions
        {
            SuppressDiagnosticsCallback = _ => true
        });
        var kycSimulated = app.Services.GetRequiredService<KycOptions>().IsSimulated;
        app.UseStatusCodePages(status =>
        {
            var http = status.HttpContext;
            var result = PropertyEndpoints.OwnsPath(http.Request.Path)
                ? PropertyEndpoints.FrameworkProblem(http.Response.StatusCode)
                : RentalEndpoints.OwnsPath(http.Request.Path)
                ? RentalEndpoints.FrameworkProblem(http.Response.StatusCode)
                : ContractEndpoints.OwnsPath(http.Request.Path)
                ? ContractEndpoints.FrameworkProblem(http.Response.StatusCode)
                : WorkItemEndpoints.OwnsPath(http.Request.Path)
                ? WorkItemEndpoints.FrameworkProblem(http.Response.StatusCode)
                : InvoiceEndpoints.OwnsPath(http.Request.Path)
                ? InvoiceEndpoints.FrameworkProblem(http.Request, http.Response.StatusCode)
                : kycSimulated && KycEndpoints.OwnsPath(http.Request.Path)
                    ? KycEndpoints.FrameworkProblem(http.Response.StatusCode)
                    : Results.Problem(statusCode: http.Response.StatusCode,
                        extensions: new Dictionary<string, object?> { ["traceId"] = RequestTrace.Id(http) });
            return result.ExecuteAsync(http);
        });
        if (!app.Environment.IsDevelopment() && !app.Environment.IsEnvironment("Testing"))
        {
            app.UseHsts();
        }

        app.UseCors();
        app.UseRateLimiter();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapTechnicalHealth();
        app.MapIdentityEndpoints();
        app.MapKycEndpoints();
        app.MapNotificationEndpoints();
        app.MapPropertyEndpoints();
        app.MapRentalEndpoints();
        app.MapContractEndpoints();
        app.MapInvoiceEndpoints();
        app.MapChatEndpoints();
        app.MapSupportEndpoints();
        app.MapFileEndpoints();
        app.MapWorkItemEndpoints();
        if (app.Environment.IsDevelopment() || app.Environment.IsEnvironment("Testing"))
        {
            app.MapOpenApi();
        }

        return app;
    }
}
