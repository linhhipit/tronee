using Microsoft.Extensions.DependencyInjection.Extensions;
using Tronee.Api.Features.Communication.Notifications;
using Tronee.Api.Features.Property;

namespace Tronee.Api.Infrastructure.Composition;

internal static class NotificationServiceRegistration
{
    internal static void AddNotificationRuntime(this IServiceCollection services, IHostEnvironment environment,
        IConfiguration configuration)
    {
        services.AddScoped<NotificationStore>();
        services.AddScoped<INotificationTransaction>(container => container.GetRequiredService<NotificationStore>());
        services.AddScoped<INotificationInboxStore>(container => container.GetRequiredService<NotificationStore>());
        services.AddScoped<NotificationInbox>();
        services.AddScoped<NotificationPublisher>();
        services.AddScoped<BusinessNotificationPublisher>();
        services.TryAddScoped<INotificationTargetAccess, NotificationTargetSources>();
        services.AddScoped<INotificationTargetSource, ContractNotificationTargets>();
        services.AddScoped<INotificationTargetSource, OccupancyInvitationTargets>();
        services.AddScoped<INotificationTargetSource, EarlyEndTargets>();
        services.AddScoped<INotificationTargetSource, InvoiceNotificationTargets>();
        services.AddScoped<INotificationTargetSource, RentalRequestNotificationTargets>();
        services.AddScoped<INotificationTargetSource, PropertyNotificationTargets>();
        services.AddScoped<OutboxEmailLeases>();
        services.AddScoped<INotificationEmailQueue, NotificationEmailQueue>();
        services.AddScoped<INotificationEmailRecipients, NotificationEmailRecipients>();

        // Email:Mode decides alone, in every environment. Without it, intended work stays queued.
        if (SmtpEmailSettings.FromConfiguration(configuration) is { } smtp)
        {
            services.AddSingleton(smtp);
            services.AddEmailWorker<SmtpEmailSender>(configuration);
        }
        // The sink is available only in isolated environments and runs only when configured.
        // This preserves the existing outbox fixtures.
        else if ((environment.IsDevelopment() || environment.IsEnvironment("Testing")) &&
            configuration.GetValue<bool>("Notifications:EnableLocalEmailWorker"))
        {
            services.AddEmailWorker<RedactedEmailSender>(configuration);
        }
    }

    private static void AddEmailWorker<TSender>(this IServiceCollection services, IConfiguration configuration)
        where TSender : class, INotificationEmailSender, IVerificationEmailSender
    {
        var origin = NotificationEmailContentFactory.ParseOrigin(configuration["Notifications:WebOrigin"]);
        services.AddSingleton(new NotificationEmailContentFactory(origin));
        services.AddSingleton<TSender>();
        services.AddSingleton<INotificationEmailSender>(container => container.GetRequiredService<TSender>());
        services.AddSingleton<IVerificationEmailSender>(container => container.GetRequiredService<TSender>());
        services.AddScoped<NotificationEmailWorker>();
        services.AddScoped<VerificationOutboxWorker>();
        services.AddHostedService<NotificationEmailHost>();
    }
}
