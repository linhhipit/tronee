using MailKit.Security;
using MimeKit;
using Tronee.Api.Infrastructure;

namespace Tronee.Api.Features.Communication.Notifications;

internal enum SmtpSecurity { None, StartTls, ImplicitTls }

internal sealed record SmtpEmailSettings(
    string Host, int Port, SmtpSecurity Security, string FromAddress, string? Username, string? Password)
{
    internal const string FromName = "Tronee";

    internal SecureSocketOptions SocketOptions => Security switch
    {
        // StartTls fails when the server does not offer the upgrade. StartTlsWhenAvailable would continue in clear text.
        SmtpSecurity.StartTls => SecureSocketOptions.StartTls,
        SmtpSecurity.ImplicitTls => SecureSocketOptions.SslOnConnect,
        _ => SecureSocketOptions.None
    };

    // The generated record text would include the password.
    public override string ToString() => nameof(SmtpEmailSettings);

    // Returns null when email delivery is not switched on. Errors name the setting and never its value.
    internal static SmtpEmailSettings? FromConfiguration(IConfiguration configuration)
    {
        switch (configuration["Email:Mode"])
        {
            case null:
                return null;
            case "Smtp":
                break;
            default:
                throw new InvalidOperationException("Email:Mode must be Smtp, or unset to keep email delivery off.");
        }

        string[] required = ["Smtp:Host", "Smtp:Security", "Email:From", "Notifications:WebOrigin"];
        var missing = required.Where(key => string.IsNullOrWhiteSpace(configuration[key])).ToArray();
        if (missing.Length > 0)
            throw new InvalidOperationException($"Email:Mode=Smtp requires {string.Join(", ", missing)}.");

        var security = configuration["Smtp:Security"] switch
        {
            nameof(SmtpSecurity.None) => SmtpSecurity.None,
            nameof(SmtpSecurity.StartTls) => SmtpSecurity.StartTls,
            nameof(SmtpSecurity.ImplicitTls) => SmtpSecurity.ImplicitTls,
            _ => throw new InvalidOperationException("Smtp:Security must be None, StartTls or ImplicitTls.")
        };

        var username = NullIfEmpty(configuration["Smtp:Username"]);
        var password = NullIfEmpty(configuration["Smtp:Password"]);
        if ((username is null) != (password is null))
            throw new InvalidOperationException("Smtp:Username and Smtp:Password must be set together.");
        if (username is not null && security == SmtpSecurity.None)
            throw new InvalidOperationException("Smtp:Username requires Smtp:Security=StartTls or ImplicitTls.");

        var from = configuration["Email:From"]!;
        if (!from.All(char.IsAscii) || !TryParseAddress(from, out _))
            throw new InvalidOperationException("Email:From must be a single ASCII email address without a display name.");

        var server = InfrastructureSettings.Smtp(configuration.GetSection("Smtp"));
        var port = configuration["Smtp:Port"] is not null ? server.Port : security switch
        {
            SmtpSecurity.StartTls => 587,
            SmtpSecurity.ImplicitTls => 465,
            _ => server.Port
        };
        return new(server.Host!, port, security, from, username, password);
    }

    // Accepts one bare address. Lists, display names, comments and line breaks do not survive the round trip.
    internal static bool TryParseAddress(string value, out MailboxAddress address) =>
        MailboxAddress.TryParse(value, out address!) && address.Address == value &&
        address.Domain.Length > 0 && !value.Any(char.IsControl);

    private static string? NullIfEmpty(string? value) => string.IsNullOrEmpty(value) ? null : value;
}
