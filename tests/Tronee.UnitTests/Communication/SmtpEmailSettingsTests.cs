using Microsoft.Extensions.Configuration;
using Tronee.Api.Features.Communication.Notifications;

namespace Tronee.UnitTests.Communication;

public sealed class SmtpEmailSettingsTests
{
    [Fact]
    public void Delivery_stays_off_until_the_mode_is_set()
    {
        Assert.Null(Read(("Email:Mode", null)));
    }

    [Theory]
    [InlineData("")]
    [InlineData("smtp")]
    [InlineData("canary-value")]
    public void Unknown_mode_stops_startup(string mode)
    {
        var error = Assert.Throws<InvalidOperationException>(() => Read(("Email:Mode", mode)));
        Assert.Contains("Email:Mode", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("canary", error.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Smtp:Host")]
    [InlineData("Smtp:Security")]
    [InlineData("Email:From")]
    [InlineData("Notifications:WebOrigin")]
    public void Missing_setting_is_named(string key)
    {
        var error = Assert.Throws<InvalidOperationException>(() => Read((key, null)));
        Assert.Contains(key, error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("canary", error.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Smtp:Security", "canary-value")]
    [InlineData("Smtp:Security", "0")]
    [InlineData("Smtp:Security", "StartTlsWhenAvailable")]
    [InlineData("Email:From", "canary-value")]
    [InlineData("Email:From", "Canary <canary@example.test>")]
    [InlineData("Email:From", "canary@example.test, other@example.test")]
    [InlineData("Email:From", "canary@ví-dụ.test")]
    [InlineData("Smtp:Port", "canary-value")]
    public void Invalid_setting_is_rejected_without_its_value(string key, string value)
    {
        var error = Assert.Throws<InvalidOperationException>(() => Read((key, value)));
        Assert.Contains(key.Split(':')[0], error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("canary", error.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("None", "user", "canary-password")]
    [InlineData("StartTls", "user", null)]
    [InlineData("StartTls", null, "canary-password")]
    public void Credentials_need_encryption_and_both_parts(string security, string? username, string? password)
    {
        var error = Assert.Throws<InvalidOperationException>(() =>
            Read(("Smtp:Security", security), ("Smtp:Username", username), ("Smtp:Password", password)));
        Assert.Contains("Smtp:Username", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("canary", error.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("None", null, 1025)]
    [InlineData("StartTls", null, 587)]
    [InlineData("ImplicitTls", null, 465)]
    [InlineData("StartTls", "2525", 2525)]
    public void Port_follows_the_security_mode_unless_set(string security, string? port, int expected)
    {
        var settings = Read(("Smtp:Security", security), ("Smtp:Port", port));
        Assert.Equal(expected, settings!.Port);
        Assert.Equal(security, settings.Security.ToString());
        Assert.Null(settings.Username);
    }

    [Fact]
    public void Settings_text_does_not_reveal_the_password()
    {
        var settings = Read(("Smtp:Security", "ImplicitTls"), ("Smtp:Username", "user"), ("Smtp:Password", "canary-password"));
        Assert.Equal("canary-password", settings!.Password);
        Assert.DoesNotContain("canary", settings.ToString(), StringComparison.Ordinal);
    }

    private static SmtpEmailSettings? Read(params (string Key, string? Value)[] overrides)
    {
        var values = new Dictionary<string, string?>
        {
            ["Email:Mode"] = "Smtp",
            ["Email:From"] = "canary-from@example.test",
            ["Smtp:Host"] = "canary-host",
            ["Smtp:Security"] = "None",
            ["Notifications:WebOrigin"] = "https://canary.example.test"
        };
        foreach (var (key, value) in overrides)
            values[key] = value;
        return SmtpEmailSettings.FromConfiguration(new ConfigurationBuilder().AddInMemoryCollection(values).Build());
    }
}
