using System.Net;
using Microsoft.AspNetCore.HttpOverrides;
using Npgsql;
using StackExchange.Redis;

namespace Tronee.Api.Infrastructure;

internal static class InfrastructureSettings
{
    public static NpgsqlConnectionStringBuilder Postgres(string? value)
    {
        const string setting = "ConnectionStrings:Postgres";
        if (string.IsNullOrWhiteSpace(value))
        {
            throw Invalid(setting, "is required");
        }

        NpgsqlConnectionStringBuilder options;
        try
        {
            options = new NpgsqlConnectionStringBuilder(value);
        }
        catch (ArgumentException)
        {
            throw Invalid(setting, "must be a valid Npgsql connection string");
        }
        catch (FormatException)
        {
            throw Invalid(setting, "must be a valid Npgsql connection string");
        }

        if (string.IsNullOrWhiteSpace(options.Host) || string.IsNullOrWhiteSpace(options.Database) ||
            string.IsNullOrWhiteSpace(options.Username))
        {
            throw Invalid(setting, "must explicitly provide Host, Database and Username");
        }

        if (!options.ShouldSerialize("SSL Mode"))
        {
            options.SslMode = SslMode.VerifyFull;
        }

        options.Pooling = true;
        options.Timeout = 2;
        options.CommandTimeout = 2;
        options.CancellationTimeout = 500;
        options.IncludeErrorDetail = false;
        options.LogParameters = false;
        options.PersistSecurityInfo = false;
        return options;
    }

    /// <summary>For the operator commands. No request waits for them, and a cold start on a busy server can take longer
    /// to connect than the API allows itself.</summary>
    public static NpgsqlConnectionStringBuilder OperatorPostgres(string? value)
    {
        var options = Postgres(value);
        options.Timeout = 15;
        options.CommandTimeout = 60;
        return options;
    }

    public static ConfigurationOptions Redis(string? value)
    {
        const string setting = "ConnectionStrings:Redis";
        if (string.IsNullOrWhiteSpace(value))
        {
            throw Invalid(setting, "is required");
        }

        ConfigurationOptions options;
        try
        {
            options = ConfigurationOptions.Parse(value);
        }
        catch (ArgumentException)
        {
            throw Invalid(setting, "must be a valid StackExchange.Redis configuration");
        }
        catch (FormatException)
        {
            throw Invalid(setting, "must be a valid StackExchange.Redis configuration");
        }

        if (options.EndPoints.Count == 0)
        {
            throw Invalid(setting, "must include at least one endpoint");
        }

        options.AbortOnConnectFail = false;
        options.ConnectRetry = 0;
        options.ConnectTimeout = 2_000;
        options.SyncTimeout = 1_500;
        options.AsyncTimeout = 1_500;
        options.BacklogPolicy = BacklogPolicy.FailFast;
        return options;
    }

    public static SmtpSettings Smtp(IConfigurationSection section)
    {
        const string setting = "Smtp";
        var host = section["Host"];
        var port = section["Port"];
        if (string.IsNullOrWhiteSpace(host) && port is null)
        {
            return new SmtpSettings(null, 1025);
        }

        if (string.IsNullOrWhiteSpace(host) || Uri.CheckHostName(host) == UriHostNameType.Unknown)
        {
            throw Invalid(setting, "must contain a valid Host");
        }

        if (port is null)
        {
            return new SmtpSettings(host, 1025);
        }

        if (!int.TryParse(port, out var portNumber) || portNumber is < 1 or > 65535)
        {
            throw Invalid(setting, "must contain a Port between 1 and 65535");
        }

        return new SmtpSettings(host, portNumber);
    }

    public static string[] CorsOrigins(IConfigurationSection section)
    {
        var origins = section.Get<string[]>() ?? [];
        foreach (var origin in origins)
        {
            if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri) ||
                (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp) ||
                !string.Equals(origin, uri.GetLeftPart(UriPartial.Authority), StringComparison.Ordinal) ||
                !string.IsNullOrEmpty(uri.UserInfo) ||
                Uri.CheckHostName(uri.Host) == UriHostNameType.Unknown)
            {
                throw Invalid("Cors:AllowedOrigins", "must contain canonical HTTP origins without a path");
            }
        }

        return origins;
    }

    public static ForwardedHeadersOptions? TrustedForwarding(IConfigurationSection section)
    {
        var proxies = section.GetSection("KnownProxies").Get<string[]>() ?? [];
        var networks = section.GetSection("KnownNetworks").Get<string[]>() ?? [];
        if (proxies.Length == 0 && networks.Length == 0)
        {
            return null;
        }

        var options = new ForwardedHeadersOptions
        {
            ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto,
            ForwardLimit = 1
        };
        // The framework trusts loopback by default. Use only the explicit allowlist.
        options.KnownProxies.Clear();
        options.KnownIPNetworks.Clear();

        foreach (var proxy in proxies)
        {
            if (!IPAddress.TryParse(proxy, out var address) ||
                address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any))
            {
                throw Invalid("ForwardedHeaders:KnownProxies", "must contain concrete IP addresses");
            }

            options.KnownProxies.Add(address);
        }

        foreach (var network in networks)
        {
            if (!System.Net.IPNetwork.TryParse(network, out var range) || range.PrefixLength == 0)
            {
                throw Invalid("ForwardedHeaders:KnownNetworks", "must contain IP networks with a nonzero CIDR prefix");
            }

            options.KnownIPNetworks.Add(range);
        }

        return options;
    }

    private static InvalidOperationException Invalid(string setting, string reason) =>
        new($"Configuration key '{setting}' {reason}.");
}

internal sealed record SmtpSettings(string? Host, int Port);
