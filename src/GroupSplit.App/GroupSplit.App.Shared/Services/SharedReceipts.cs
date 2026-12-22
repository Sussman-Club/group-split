using Microsoft.AspNetCore.Components.Forms;

namespace GroupSplit.App.Shared.Services;

/// <summary>
/// Receipt files another app shared into this one (#547), held until the receipt inbox takes
/// them. The Android app offers them from the share sheet; the inbox imports them the same way
/// as files chosen with Add receipt. Only the Android app registers it.
/// </summary>
public sealed class SharedReceipts
{
    /// <summary>The upload limit the inbox applies to a chosen file.</summary>
    public const long MaximumLength = 10 * 1024 * 1024;

    /// <summary>
    /// The most files one share hands over. Fewer than one pick with Add receipt, because
    /// these are all held in memory from the start.
    /// </summary>
    public const int MaximumFiles = 20;

    /// <summary>What the receipt reader takes: photos and PDFs.</summary>
    public static readonly IReadOnlySet<string> ContentTypes =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "image/jpeg", "image/png", "image/webp", "application/pdf" };

    private readonly Lock _gate = new();
    private Share? _pending;

    /// <param name="Files">The files that can be read as receipts.</param>
    /// <param name="Refused">How many were left out: not a photo or a PDF, too large, or past <see cref="MaximumFiles"/>.</param>
    public sealed record Share(IReadOnlyList<IBrowserFile> Files, int Refused);

    public bool HasPending
    {
        get
        {
            lock (_gate)
            {
                return _pending is not null;
            }
        }
    }

    public static bool Accepts(string? contentType, long length) =>
        contentType is not null && ContentTypes.Contains(contentType) && length is > 0 and <= MaximumLength;

    /// <summary>Replaces anything not yet taken: the newest share is the one somebody means.</summary>
    public void Offer(Share share)
    {
        lock (_gate)
        {
            _pending = share;
        }

        Offered?.Invoke();
    }

    /// <summary>Raised on each offer, for an inbox already on screen.</summary>
    public event Action? Offered;

    public Share? Take()
    {
        lock (_gate)
        {
            var share = _pending;
            _pending = null;
            return share;
        }
    }
}
