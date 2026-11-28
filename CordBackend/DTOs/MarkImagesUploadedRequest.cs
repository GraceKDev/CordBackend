namespace CordBackend.DTOs;

/// <summary>Image identifiers the client finished uploading to S3.</summary>
public sealed class MarkImagesUploadedRequest
{
    public List<string> ImageIds { get; set; } = [];
}
