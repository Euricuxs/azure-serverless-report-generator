namespace ReportFunctions.Services;

public static class BlobUriSanitizer
{
    public static Uri RemoveQueryAndFragment(Uri blobUri)
    {
        ArgumentNullException.ThrowIfNull(blobUri);

        var sanitizedUri = new UriBuilder(blobUri)
        {
            Query = string.Empty,
            Fragment = string.Empty
        };

        return sanitizedUri.Uri;
    }
}
