namespace GroupSplit.Data.Entities;

/// <summary>
/// The random local part of a user's receipt forwarding address. Anyone who knows it can put
/// files in that user's receipt inbox, so it is long, unguessable, and replaced on request.
/// </summary>
public sealed class ReceiptForwardingAddress : Entity
{
    public const int TokenLength = 16;

    public Guid UserId { get; set; }
    public string Token { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
}
