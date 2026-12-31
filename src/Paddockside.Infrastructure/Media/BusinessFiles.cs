using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;

namespace Paddockside.Infrastructure.Media;

/// <summary>
/// Deletes every stored file of one business. All of them are named "{tenant id}/…"; the slash is part of what's matched, so
/// nothing of another business's can be.
/// </summary>
internal static class BusinessFiles
{
    public static async Task DeleteAsync(BlobContainerClient container, Guid tenantId, CancellationToken cancellationToken)
    {
        var folder = Folder(tenantId) + "/";
        await Parallel.ForEachAsync(container.GetBlobsAsync(BlobTraits.None, BlobStates.None, folder, cancellationToken),
            new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = cancellationToken },
            async (blob, ct) => await container.GetBlobClient(blob.Name).DeleteIfExistsAsync(DeleteSnapshotsOption.IncludeSnapshots, cancellationToken: ct));
    }

    public static void Delete(string root, Guid tenantId)
    {
        var folder = Path.Combine(root, Folder(tenantId));
        if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
    }

    private static string Folder(Guid tenantId) =>
        tenantId == Guid.Empty ? throw new ArgumentException("A business is needed.", nameof(tenantId)) : tenantId.ToString();
}
