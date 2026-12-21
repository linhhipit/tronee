namespace Tronee.Api.Features.Communication.Notifications;

internal sealed record NotificationEmailContent(string Title, string Body, Uri Link);

internal sealed class NotificationEmailContentFactory(Uri webOrigin)
{
    internal static Uri ParseOrigin(string? value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var origin) ||
            (origin.Scheme != Uri.UriSchemeHttps && !(origin.Scheme == Uri.UriSchemeHttp && origin.IsLoopback)) ||
            origin.UserInfo.Length != 0 || origin.AbsolutePath != "/" ||
            origin.Query.Length != 0 || origin.Fragment.Length != 0)
        {
            throw new InvalidOperationException("Notifications:WebOrigin must be an HTTPS origin or loopback HTTP origin.");
        }

        return origin;
    }

    internal NotificationEmailContent ForNotification(NotificationEmailJob job)
    {
        var path = job.Kind == NotificationKind.ContractReady && job.TargetId is { } contractId && contractId != Guid.Empty
            ? $"/hop-dong/{contractId:D}"
            : "/thong-bao";
        var body = job.Body;
        if (job.Kind == NotificationKind.ContractReady && job.SigningDeadline is { } deadline)
        {
            var vietnamTime = deadline.ToOffset(TimeSpan.FromHours(7));
            body = FormattableString.Invariant($"{body} Hạn ký chung: {vietnamTime:HH:mm dd/MM/yyyy} (giờ Việt Nam).");
        }

        return new(job.Title, body, new Uri(webOrigin, path));
    }

    internal NotificationEmailContent ForVerification(string token)
    {
        var link = new UriBuilder(new Uri(webOrigin, "/xac-minh-email"))
        {
            Fragment = $"token={Uri.EscapeDataString(token)}"
        };
        return new("Xác minh địa chỉ email", "Mở Tronee để xác minh địa chỉ email của bạn.", link.Uri);
    }
}
