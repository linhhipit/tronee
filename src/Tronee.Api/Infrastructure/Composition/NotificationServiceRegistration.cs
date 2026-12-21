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
        services.AddScoped<INotificationTargetSource, RentalRequestNotificationTargets>();
        services.AddScoped<INotificationTargetSource, PropertyNotificationTargets>();
        services.AddScoped<OutboxEmailLeases>();
        services.AddScoped<INotificationEmailQueue, NotificationEmailQueue>();
        services.AddScoped<INotificationEmailRecipients, NotificationEmailRecipients>();

        // The sink is available only in isolated environments and runs only when configured.
        // This preserves the existing outbox fixtures and keeps intended work queued elsewhere.
        if ((environment.IsDevelopment() || environment.IsEnvironment("Testing")) &&
            configuration.GetValue<bool>("Notifications:EnableLocalEmailWorker"))
        {
            var origin = NotificationEmailContentFactory.ParseOrigin(configuration["Notifications:WebOrigin"]);
            services.AddSingleton(new NotificationEmailContentFactory(origin));
            services.AddSingleton<RedactedEmailSender>();
            services.AddSingleton<INotificationEmailSender>(container => container.GetRequiredService<RedactedEmailSender>());
            services.AddSingleton<IVerificationEmailSender>(container => container.GetRequiredService<RedactedEmailSender>());
            services.AddScoped<NotificationEmailWorker>();
            services.AddScoped<VerificationOutboxWorker>();
            services.AddHostedService<NotificationEmailHost>();
        }
    }
}
