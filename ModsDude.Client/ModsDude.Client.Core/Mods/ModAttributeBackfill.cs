using Microsoft.Extensions.Logging;
using ModsDude.Client.Core.Models;
using ModsDude.Client.Core.ModsDudeServer.Generated;
using ModsDude.Client.Core.Sync;

namespace ModsDude.Client.Core.Mods;

/// <inheritdoc cref="IModAttributeBackfill"/>
public sealed class ModAttributeBackfill(
    IModStore modStore,
    IContentStoreProvider contentStores,
    IModsClient modsClient,
    ILogger<ModAttributeBackfill> logger)
    : IModAttributeBackfill
{
    /// <summary>Reads are local and the requests small, so a few at a time keeps both busy.</summary>
    public const int MaxConcurrentVersions = 4;


    public async Task<IReadOnlyList<ModAttributeBackfillItem>> PlanAsync(IReadOnlyList<ModAttributeBackfillRepo> repos, CancellationToken cancellationToken)
    {
        var stores = contentStores.GetAllStores().Where(x => x.IsMarked).ToList();

        if (stores.Count == 0)
        {
            return [];
        }

        var items = new List<ModAttributeBackfillItem>();

        foreach (var repo in repos.Where(CanWrite).OrderBy(x => x.Id))
        {
            var revision = repo.ModAdapter!.AttributesRevision;

            foreach (var version in await modStore.GetAsync(repo.Id, cancellationToken))
            {
                if (version.AttributesRevision < revision && FindFile(stores, version.ContentHash) is string path)
                {
                    items.Add(new ModAttributeBackfillItem(repo, version, path));
                }
            }
        }

        return items;
    }

    public async Task RunAsync(IReadOnlyList<ModAttributeBackfillItem> items, IProgress<ModAttributeBackfillProgress> progress, CancellationToken cancellationToken)
    {
        var completed = 0;
        var written = new HashSet<Guid>();
        var options = new ParallelOptions { MaxDegreeOfParallelism = MaxConcurrentVersions, CancellationToken = cancellationToken };

        await Parallel.ForEachAsync(items, options, async (item, ct) =>
        {
            if (await BackfillAsync(item, ct))
            {
                lock (written)
                {
                    written.Add(item.Repo.Id);
                }
            }

            progress.Report(new ModAttributeBackfillProgress(Interlocked.Increment(ref completed), items.Count, item.Repo.Name));
        });

        foreach (var repoId in written.Order())
        {
            await modStore.RefreshAsync(repoId, cancellationToken);
        }
    }


    private static bool CanWrite(ModAttributeBackfillRepo repo)
    {
        return repo.ModAdapter is not null && repo.MembershipLevel >= RepoMembershipLevel.Member;
    }

    private static string? FindFile(IReadOnlyList<ContentStore> stores, string contentHash)
    {
        return stores.FirstOrDefault(x => x.Contains(contentHash))?.GetBlobPath(contentHash);
    }

    /// <returns>Whether the server took a new set.</returns>
    private async Task<bool> BackfillAsync(ModAttributeBackfillItem item, CancellationToken cancellationToken)
    {
        var version = item.Version;

        if (await ReadAsync(item, cancellationToken) is not { } attributes)
        {
            return false;
        }

        try
        {
            await modsClient.SetModVersionAttributesV1Async(
                item.Repo.Id,
                version.ModId,
                version.VersionId,
                new SetModVersionAttributesRequest()
                {
                    Attributes = [.. attributes.Select(x => new ModAttributeDto() { Key = x.Key, Value = x.Value })],
                    AttributesRevision = item.Repo.ModAdapter!.AttributesRevision
                },
                cancellationToken);

            return true;
        }
        catch (ApiException<CustomProblemDetails> exception)
        {
            logger.LogWarning(exception, "The server refused the attributes of {ModId} {VersionId} in repo {RepoId} ({ProblemType}); they stay as they are.",
                version.ModId, version.VersionId, item.Repo.Id, exception.Result.Type);

            return false;
        }
    }

    /// <returns>Null where the file is not a mod or could not be read, which is logged.</returns>
    private async Task<IReadOnlyList<ModAttribute>?> ReadAsync(ModAttributeBackfillItem item, CancellationToken cancellationToken)
    {
        var version = item.Version;

        try
        {
            var attributes = await item.Repo.ModAdapter!.ReadAttributesAsync(item.FilePath, cancellationToken);

            if (attributes is null)
            {
                logger.LogWarning("The stored file of {ModId} {VersionId} in repo {RepoId} does not read as a mod; its attributes stay as they are.",
                    version.ModId, version.VersionId, item.Repo.Id);

                return null;
            }

            return ModAttributeLimits.Fit(attributes);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // Includes a file the store tidied away since the plan, which the next run will not plan again.
            logger.LogWarning(exception, "Could not read the attributes of {ModId} {VersionId} in repo {RepoId} from {File}; they stay as they are.",
                version.ModId, version.VersionId, item.Repo.Id, item.FilePath);

            return null;
        }
    }
}
