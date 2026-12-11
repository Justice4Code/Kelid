using System.Text.RegularExpressions;
using MailKit.Net.Smtp;
using MimeKit;

namespace Kelid.Api.Checkout.Alerts;

internal sealed class FulfillmentAlertOptions
{
    public const string Section = "Checkout:Alerts";
    public TelegramAlertOptions Telegram { get; set; } = new();
    public EmailAlertOptions Email { get; set; } = new();
    public Uri? OperationsUrl { get; set; }
}

internal sealed class TelegramAlertOptions
{
    public string? BotToken { get; set; }
    public string? ChatId { get; set; }

    public bool Enabled => BotToken is not null || ChatId is not null;
    public bool IsValid() => !Enabled ||
        (BotToken is { } token && Regex.IsMatch(token, @"\A[0-9]+:[A-Za-z0-9_-]+\z") &&
         !string.IsNullOrWhiteSpace(ChatId));
}

internal sealed class EmailAlertOptions
{
    public string? Host { get; set; }
    public int Port { get; set; } = 587;
    public bool UseImplicitTls { get; set; }
    public string? From { get; set; }
    public string? To { get; set; }
    public string? Username { get; set; }
    public string? Password { get; set; }

    public bool Enabled => Host is not null || From is not null || To is not null ||
        Username is not null || Password is not null;

    public bool IsValid() => !Enabled ||
        (Uri.CheckHostName(Host) != UriHostNameType.Unknown && Port is >= 1 and <= 65535 &&
         From is { } from && To is { } to &&
         MailboxAddress.TryParse(from, out var sender) && !string.IsNullOrEmpty(sender.Domain) &&
         MailboxAddress.TryParse(to, out var recipient) && !string.IsNullOrEmpty(recipient.Domain) &&
         (Username is null && Password is null ||
          !string.IsNullOrWhiteSpace(Username) && !string.IsNullOrEmpty(Password)));
}

internal static class FulfillmentAlertRegistration
{
    public static void AddFulfillmentAlerts(this IServiceCollection services)
    {
        services.AddOptions<FulfillmentAlertOptions>()
            .BindConfiguration(FulfillmentAlertOptions.Section)
            .Validate(options => options.Telegram.IsValid(), "Telegram alerts require a bot token and chat ID.")
            .Validate(options => options.Email.IsValid(), "Email alerts require an SMTP host, port, sender and recipient.")
            .Validate(options => options.OperationsUrl is null ||
                (options.OperationsUrl.IsAbsoluteUri && options.OperationsUrl.Scheme == Uri.UriSchemeHttps),
                "The fulfillment alert operations URL must use HTTPS.")
            .ValidateOnStart();

        services.AddHttpClient(FulfillmentAlertSender.TelegramClient, client =>
        {
            client.BaseAddress = new Uri("https://api.telegram.org/");
            client.MaxResponseContentBufferSize = 64 * 1024;
        })
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false
            })
            // The bot token is part of Telegram's request path.
            .RemoveAllLoggers();

        services.AddSingleton<Func<SmtpClient>>(() => new SmtpClient());
        services.AddSingleton<FulfillmentAlertStore>();
        services.AddSingleton<FulfillmentAlertSender>();
        services.AddHostedService<FulfillmentAlertWorker>();
    }
}
