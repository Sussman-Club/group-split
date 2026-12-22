using FirebaseAdmin;
using FirebaseAdmin.Messaging;
using Google.Apis.Auth.OAuth2;
using GroupSplit.Shared;

namespace GroupSplit.API.Services.Push;

public interface IPushSender
{
    // False means the token is permanently unregistered; other failures are retried.
    Task<bool> SendAsync(string token, Guid groupId, string groupName, Guid deliveryId, CancellationToken ct,
        PushNotificationKind kind = PushNotificationKind.ExpenseCreated, string? requestToken = null, Guid? expenseId = null,
        int count = 1);
}

public sealed class FirebasePushSender(IConfiguration config, TimeProvider clock) : IPushSender, IDisposable
{
    private FirebaseApp? app;

    public async Task<bool> SendAsync(string token, Guid groupId, string groupName, Guid deliveryId, CancellationToken ct,
        PushNotificationKind kind = PushNotificationKind.ExpenseCreated, string? requestToken = null, Guid? expenseId = null,
        int count = 1)
    {
        if (!config.GetValue<bool>("Push:Enabled"))
        {
            throw new InvalidOperationException("Push delivery is disabled.");
        }

        app ??= FirebaseApp.Create(new AppOptions
        {
            Credential = await CredentialAsync(config, ct),
            ProjectId = config["Push:ProjectId"]
        }, "groupsplit-push");
        try
        {
            await FirebaseMessaging.GetMessaging(app).SendAsync(
                CreateMessage(token, groupId, groupName, deliveryId, clock.GetUtcNow(), kind, requestToken, config["Push:WebBaseUrl"], expenseId, count), ct);
            return true;
        }
        catch (FirebaseMessagingException error) when (error.MessagingErrorCode == MessagingErrorCode.Unregistered)
        {
            return false;
        }
    }

    internal static Task<GoogleCredential> CredentialAsync(IConfiguration config, CancellationToken ct)
    {
        var encoded = config["Push:ServiceAccountBase64"];
        if (string.IsNullOrWhiteSpace(encoded))
        {
            return GoogleCredential.GetApplicationDefaultAsync(ct);
        }
        // Select the credential type explicitly: deployment configuration must never load
        // arbitrary external-account credential definitions or write a private key to disk.
        try
        {
            var json = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(encoded));
            return Task.FromResult(GoogleCredential.FromServiceAccountCredential(
                CredentialFactory.FromJson<ServiceAccountCredential>(json)));
        }
        catch (Exception error) when (error is ArgumentException or FormatException or InvalidOperationException or System.Text.Json.JsonException
                                      or Newtonsoft.Json.JsonException or System.Security.Cryptography.CryptographicException)
        {
            throw new InvalidOperationException("The Firebase service-account configuration is invalid.");
        }
    }

    internal static Message CreateMessage(string token, Guid groupId, string groupName,
        Guid deliveryId, DateTimeOffset sentAt,
        PushNotificationKind kind = PushNotificationKind.ExpenseCreated, string? requestToken = null, string? webBaseUrl = null,
        Guid? expenseId = null, int count = 1) => new()
        {
            Token = token,
            Notification = new Notification { Title = "Group Split", Body = PushNotificationKinds.Body(kind, groupName, count) },
            Data = Data(kind, groupId, requestToken, deliveryId, expenseId),
            Webpush = Webpush(kind, groupId, requestToken, webBaseUrl, expenseId),
            Apns = new ApnsConfig
            {
                Headers = new Dictionary<string, string>
                {
                    ["apns-push-type"] = "alert",
                    ["apns-priority"] = "10",
                    ["apns-expiration"] = sentAt.AddHours(1).ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture),
                    // Replaces the group's last one of this kind, like the Android tag below.
                    ["apns-collapse-id"] = PushNotificationKinds.Tag(kind, groupId) ?? deliveryId.ToString()
                },
                Aps = new Aps { Sound = "default", ThreadId = groupId == Guid.Empty ? "account" : groupId.ToString() }
            },
            Android = new AndroidConfig
            {
                TimeToLive = TimeSpan.FromHours(1),
                Notification = new AndroidNotification
                {
                    ChannelId = PushNotificationKinds.Channel(kind),
                    // A grouped kind replaces the group's last one instead of stacking (#567).
                    Tag = PushNotificationKinds.Tag(kind, groupId) ?? deliveryId.ToString(),
                    // FirebaseAdmin serializes an unset DateTime as year 1. Android then shows
                    // an age of thousands of years on notifications it displays in the background.
                    EventTimestamp = sentAt.UtcDateTime
                }
            }
        };

    private static WebpushConfig? Webpush(PushNotificationKind kind, Guid groupId, string? requestToken, string? baseUrl,
        Guid? expenseId)
    {
        var route = PushNotificationKinds.Route(kind, groupId, requestToken, expenseId);
        if (route is null || !Uri.TryCreate(baseUrl, UriKind.Absolute, out var origin) || origin.Scheme != Uri.UriSchemeHttps)
        {
            return null;
        }

        return new WebpushConfig
        {
            FcmOptions = new WebpushFcmOptions { Link = new Uri(origin, route).AbsoluteUri },
            Headers = new Dictionary<string, string> { ["TTL"] = "3600" },
            // The browser replaces the group's last one too, and still alerts for the new one.
            Notification = PushNotificationKinds.Tag(kind, groupId) is { } tag
                ? new WebpushNotification { Tag = tag, Renotify = true }
                : null
        };
    }

    private static Dictionary<string, string> Data(PushNotificationKind kind, Guid groupId, string? requestToken, Guid deliveryId,
        Guid? expenseId)
    {
        var data = new Dictionary<string, string> { ["notificationKind"] = kind.ToString(), ["deliveryId"] = deliveryId.ToString() };
        if (PushNotificationKinds.Route(kind, groupId, requestToken, expenseId) is { } route)
        {
            data["route"] = route;
        }

        if (groupId != Guid.Empty)
        {
            data["groupId"] = groupId.ToString();
        }

        if (requestToken is not null)
        {
            data["requestToken"] = requestToken;
        }

        if (expenseId is { } expense)
        {
            data["expenseId"] = expense.ToString();
        }

        return data;
    }

    public void Dispose() => app?.Delete();
}
