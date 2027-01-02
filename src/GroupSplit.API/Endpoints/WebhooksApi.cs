using System.Text.Json;
using GroupSplit.API.Services.BackgroundJobs;
using GroupSplit.API.Services.Banking;
using GroupSplit.API.Services.ReceiptForwarding;
using GroupSplit.Data;
using GroupSplit.Jobs;
using GroupSplit.Shared;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Options;

namespace GroupSplit.API.Endpoints;

/// <summary>
/// Where a bank provider tells us something has changed, and where Resend says an email
/// arrived for a receipt forwarding address.
/// </summary>
/// <remarks>
/// The only anonymous routes in the API, and they have to be: the caller is somebody else's
/// server, which has no account here and no token. What stands in for authentication is the
/// sender's signature over the exact bytes it sent, checked before anything else looks at
/// the body.
/// <para>
/// The provider is a path segment rather than a header, so a second provider is a second
/// key in the container and no change here, and so an unknown one is answered by routing
/// rather than by parsing something nobody can verify.
/// </para>
/// </remarks>
public static class WebhooksApi
{
    /// <summary>
    /// Public so the host can leave it out of HTTPS redirection: a provider POSTs once and
    /// reads the status code, and a redirect is a failed delivery whatever it points at.
    /// </summary>
    public const string Prefix = "/webhooks";

    /// <summary>
    /// How much of an anonymous caller's body is read before it has proved anything. A
    /// provider's notification is a small JSON object; this is generous by two orders of
    /// magnitude and still refuses a stranger the server's 30MB default.
    /// </summary>
    private const long MaxBodyBytes = 128 * 1024;

    /// <summary>The path a provider should be told to send its webhooks to.</summary>
    public static string PathFor(string provider) => $"{Prefix}/{provider}";

    extension(IEndpointRouteBuilder routes)
    {
        public RouteGroupBuilder MapWebhooksApi()
        {
            var group = routes.MapGroup(Prefix);

            group.WithTags("Webhooks");

            group.MapProviderWebhook();
            group.MapForwardedEmailWebhook();

            return group;
        }
    }

    /// <summary>More than any receipt arrives with; the rest of a bigger email is left alone.</summary>
    internal const int MaxForwardedFiles = 10;

    extension(RouteGroupBuilder group)
    {
        /// <summary>
        /// Resend saying an email reached a receipt forwarding address. A literal segment, so
        /// it is matched before the provider route below.
        /// </summary>
        private RouteHandlerBuilder MapForwardedEmailWebhook()
        {
            return group.MapPost("email", async (
                    HttpContext httpContext,
                    IOptions<ReceiptForwardingOptions> options,
                    ReceiptForwardingService addresses,
                    ForwardedReceiptLimiter limiter,
                    IBackgroundJobQueue jobs,
                    AppDbContext db,
                    TimeProvider clock,
                    ILoggerFactory loggerFactory,
                    CancellationToken ct) =>
                {
                    var logger = loggerFactory.CreateLogger(typeof(WebhooksApi));
                    if (!options.Value.Enabled)
                    {
                        return Results.NotFound();
                    }

                    if (httpContext.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } size)
                    {
                        size.MaxRequestBodySize = MaxBodyBytes;
                    }

                    using var reader = new StreamReader(httpContext.Request.Body, leaveOpen: true);
                    var body = await reader.ReadToEndAsync(ct);
                    var headers = httpContext.Request.Headers;
                    if (!WebhookSignature.Verify(options.Value.WebhookSecret!, headers["svix-id"], headers["svix-timestamp"],
                            headers["svix-signature"], body, clock.GetUtcNow()))
                    {
                        logger.LogWarning("A forwarded email webhook failed verification and was refused.");
                        return Results.Unauthorized();
                    }

                    ForwardedEmailEvent? received;
                    try
                    {
                        received = JsonSerializer.Deserialize<ForwardedEmailEvent>(body);
                    }
                    catch (JsonException)
                    {
                        return Results.BadRequest();
                    }

                    if (received is not { Type: "email.received", Data: { } email } || !Guid.TryParse(email.EmailId, out var emailId))
                    {
                        // Some other event this webhook was subscribed to; nothing to do.
                        return Results.Ok();
                    }

                    var owners = await addresses.Owners(email.Recipients, ct);
                    if (owners.Count == 0)
                    {
                        // Sent to an address nobody has, or one since replaced. Acknowledged, so
                        // Resend does not keep retrying it.
                        logger.LogInformation("Forwarded email {EmailId} was for no current address.", emailId);
                        return Results.Ok();
                    }

                    var readable = (email.Attachments ?? [])
                        .Where(file => ReceiptFileTypes.Resolve(file.FileName ?? "", file.ContentType) is not null)
                        .ToList();
                    // A picture the body shows is a logo beside a file that is attached. When it is
                    // all the email has, it may be a photo pasted into the message, as iOS Mail
                    // and Gmail send one; the job tells the two apart by size.
                    var embedded = readable.Count > 0 && readable.All(file => file.IsDecoration);
                    var files = readable
                        .Where(file => embedded || !file.IsDecoration)
                        .Select(file => Guid.TryParse(file.Id, out var id) ? id : (Guid?)null)
                        .OfType<Guid>()
                        .Distinct()
                        .Take(MaxForwardedFiles)
                        .ToList();
                    foreach (var owner in owners)
                    {
                        // No file attached: the receipt is the email itself, as an online order
                        // confirmation usually is. Pictures the body shows go with it: the
                        // confirmation's logos, which the job skips as small, or a photo pasted
                        // into the message.
                        IEnumerable<IJob> imports = files.Count == 0 || embedded
                            ? [new ImportForwardedEmailBody(owner, emailId), .. files.Select(file => new ImportForwardedReceipt(owner, emailId, file, Embedded: true))]
                            : files.Select(file => new ImportForwardedReceipt(owner, emailId, file));
                        foreach (var import in imports)
                        {
                            if (!limiter.TryAcquire(owner))
                            {
                                // Acknowledged all the same: a retry would only meet the limit again.
                                logger.LogWarning("Forwarded email {EmailId} is over its owner's daily limit.", emailId);
                                break;
                            }

                            jobs.Enqueue(import);
                        }
                    }

                    await db.SaveChangesAsync(ct);
                    logger.LogInformation("Forwarded email {EmailId}: {Count} receipt files queued.", emailId, files.Count);
                    return Results.Ok();
                })
                .AllowAnonymous()
                .WithName("ReceiveForwardedEmailWebhook")
                .ExcludeFromDescription();
        }

        private RouteHandlerBuilder MapProviderWebhook()
        {
            // Constrained rather than matched loosely, so a segment that could not name a
            // connector never reaches the handler. It is the one caller-written value on an
            // anonymous route, and unconstrained it reached a log sink verbatim --
            // percent-decoded, newlines and all, as long as a URL allows.
            //
            // Anchored with \A and \z and not with ^ and $. Route constraints match rather
            // than parse, and in .NET a trailing "$" is happy to sit in front of a final
            // newline -- so "plaid%0A" would pass the constraint, miss the connector lookup,
            // and split the log line that says so.
            //
            // And (?-i:...) because route constraints are compiled IgnoreCase, so without it
            // this reads as lower-case only and admits "PLAID". A connector key is
            // lower-case by contract; the pattern should mean what it says.
            return group.MapPost(@"{provider:regex(\A(?-i:[a-z0-9-]+)\z):maxlength(32)}", async (
                    string provider,
                    HttpContext httpContext,
                    IServiceProvider services,
                    IBankConnectionService connections,
                    ILoggerFactory loggerFactory,
                    CancellationToken ct) =>
                {
                    var logger = loggerFactory.CreateLogger(typeof(WebhooksApi));

                    if (services.GetKeyedService<IBankConnector>(provider) is not { } connector)
                    {
                        logger.LogWarning("A webhook arrived for provider {Provider}, which nothing here speaks.", provider);
                        return Results.NotFound();
                    }

                    // Capped before a byte is read. This is an anonymous route, and
                    // everything below -- reading the body, hashing it, checking the
                    // signature -- happens before the caller has proved anything. On the
                    // server's default a stranger could spend 30MB of disk and twice that in
                    // memory per call, and a provider's notification is a fraction of this.
                    if (httpContext.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } size)
                    {
                        size.MaxRequestBodySize = MaxBodyBytes;
                    }

                    // The raw bytes, because the signature is over exactly these and a
                    // round trip through a deserializer would not reproduce them.
                    using var reader = new StreamReader(httpContext.Request.Body, leaveOpen: true);
                    var body = await reader.ReadToEndAsync(ct);

                    var headers = httpContext.Request.Headers
                        .ToDictionary(header => header.Key, header => header.Value.ToString(), StringComparer.OrdinalIgnoreCase);

                    if (!await connector.VerifyWebhookAsync(headers, body, ct))
                    {
                        // Nothing is parsed, nothing is logged from the body, and the answer
                        // says only that it was refused: an unverified caller learns nothing
                        // about what this endpoint would have done.
                        logger.LogWarning("A {Provider} webhook failed verification and was refused.", provider);
                        return Results.Unauthorized();
                    }

                    var notification = connector.ParseWebhook(body);
                    var connection = await connections.ForProviderItem(provider, notification.ProviderItemId, ct);

                    if (connection is null)
                    {
                        // An item this deployment does not know: a sandbox left over, or a
                        // connection since unlinked. Acknowledged, so the provider stops
                        // retrying something that will never mean anything here.
                        logger.LogInformation("A {Provider} webhook named an item this deployment does not have.", provider);
                        return Results.Ok();
                    }

                    await connections.ApplyWebhook(notification, connection, ct);

                    return Results.Ok();
                })
                .AllowAnonymous()
                .WithName("ReceiveProviderWebhook")
                .Produces(StatusCodes.Status200OK)
                .ProducesProblem(StatusCodes.Status401Unauthorized)
                .ProducesProblem(StatusCodes.Status404NotFound)
                // Excluded from the generated client: nothing in this app calls it, and a
                // typed method for it would only invite somebody to.
                .ExcludeFromDescription();
        }
    }
}
