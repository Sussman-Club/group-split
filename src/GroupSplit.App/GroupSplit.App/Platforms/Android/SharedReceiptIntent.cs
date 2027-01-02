using Android.Content;
using Android.Provider;
using Android.Webkit;
using GroupSplit.App.Shared.Services;
using GroupSplit.App.Shared.Services.Commands;
using GroupSplit.Shared;
using Microsoft.AspNetCore.Components.Forms;

namespace GroupSplit.App;

/// <summary>
/// Reads the files of a share-sheet intent (#547) and hands them to the receipt inbox.
/// </summary>
/// <remarks>
/// The read permission a share grants lasts as long as the activity that received it, so the
/// files are copied into memory here rather than read later by the inbox. A file that is not a
/// photo or a PDF, is over the upload limit or cannot be opened is counted as refused, and the
/// inbox says so instead of dropping it without a word.
/// </remarks>
internal static class SharedReceiptIntent
{
    public static bool IsShare(Intent? intent) =>
        intent?.Action is Intent.ActionSend or Intent.ActionSendMultiple;

    public static async Task ReceiveAsync(Context context, Intent intent)
    {
        var uris = Streams(intent).ToList();
        var files = new List<IBrowserFile>();
        var refused = Math.Max(0, uris.Count - SharedReceipts.MaximumFiles);

        foreach (var uri in uris.Take(SharedReceipts.MaximumFiles))
        {
            if (await Task.Run(() => Read(context.ContentResolver!, uri)) is { } file)
            {
                files.Add(file);
            }
            else
            {
                refused++;
            }
        }

        var services = IPlatformApplication.Current?.Services;
        if (services is null || (files.Count == 0 && refused == 0))
        {
            return;
        }

        services.GetRequiredService<SharedReceipts>().Offer(new SharedReceipts.Share(files, refused));
        services.GetRequiredService<Services.NativeLinkRouter>().OpenReceiptInbox();
    }

    private static IEnumerable<Android.Net.Uri> Streams(Intent intent)
    {
        if (intent.Action == Intent.ActionSend)
        {
            var single = OperatingSystem.IsAndroidVersionAtLeast(33)
                ? intent.GetParcelableExtra(Intent.ExtraStream, Java.Lang.Class.FromType(typeof(Android.Net.Uri))) as Android.Net.Uri
#pragma warning disable CA1422 // The typed overload is Android 13 and later.
                : intent.GetParcelableExtra(Intent.ExtraStream) as Android.Net.Uri;
#pragma warning restore CA1422
            return single is null ? [] : [single];
        }

        var several = OperatingSystem.IsAndroidVersionAtLeast(33)
            ? intent.GetParcelableArrayListExtra(Intent.ExtraStream, Java.Lang.Class.FromType(typeof(Android.Net.Uri)))
#pragma warning disable CA1422
            : intent.GetParcelableArrayListExtra(Intent.ExtraStream);
#pragma warning restore CA1422
        return several?.OfType<Android.Net.Uri>() ?? [];
    }

    private static BufferedBrowserFile? Read(ContentResolver resolver, Android.Net.Uri uri)
    {
        try
        {
            // Some apps report no type, a generic one or image/jpg. The name's extension decides,
            // as it does for Add receipt and in the API, which refuses a name without one.
            var reported = resolver.GetType(uri);
            var name = Name(resolver, uri, reported);
            if (ReceiptFileTypes.Resolve(name, reported) is not { } type)
            {
                return null;
            }

            using var source = resolver.OpenInputStream(uri);
            if (source is null)
            {
                return null;
            }

            using var buffer = new MemoryStream();
            var chunk = new byte[81920];
            int count;
            while ((count = source.Read(chunk, 0, chunk.Length)) > 0)
            {
                if (buffer.Length + count > SharedReceipts.MaximumLength)
                {
                    return null;
                }

                buffer.Write(chunk, 0, count);
            }

            return buffer.Length > 0
                ? new BufferedBrowserFile(name, type, DateTimeOffset.UtcNow, buffer.ToArray())
                : null;
        }
        catch (Exception exception) when (exception is Java.Lang.Exception or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string Name(ContentResolver resolver, Android.Net.Uri uri, string? type)
    {
        using var cursor = resolver.Query(uri, [IOpenableColumns.DisplayName], null, null, null);
        var name = cursor is not null && cursor.MoveToFirst() && cursor.GetString(0) is { Length: > 0 } shown
            ? Path.GetFileName(shown)
            : "receipt";

        // A name without a receipt's extension takes the one of the type the app reported.
        return ReceiptFileTypes.Resolve(name, null) is null
               && MimeTypeMap.Singleton?.GetExtensionFromMimeType(type) is { Length: > 0 } extension
            ? $"{name}.{extension}"
            : name;
    }
}
