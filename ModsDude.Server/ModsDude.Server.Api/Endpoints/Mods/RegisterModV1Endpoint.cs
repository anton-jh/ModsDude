using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using ModsDude.Server.Api.Authorization;
using ModsDude.Server.Api.Dtos;
using ModsDude.Server.Api.ErrorHandling;
using ModsDude.Server.Application.Dependencies;
using ModsDude.Server.Application.Services;
using ModsDude.Server.Domain.Mods;
using ModsDude.Server.Domain.RepoMemberships;
using ModsDude.Server.Domain.Repos;
using ModsDude.Server.Domain.Storage;
using ModsDude.Server.Persistence.DbContexts;
using ModsDude.Server.Persistence.EntityTypeConfigurations;
using ModsDude.Server.Persistence.Extensions;
using ModsDude.Server.Persistence.Extensions.EntityExtensions;
using ModsDude.Server.Persistence.Retention;
using ModsDude.Server.Persistence.Storage;
using System.Diagnostics;
using System.Security.Claims;

namespace ModsDude.Server.Api.Endpoints.Mods;

public class RegisterModV1Endpoint : IEndpoint
{
    public RouteHandlerBuilder Map(IEndpointRouteBuilder builder)
    {
        return builder.MapPost("repos/{repoId:guid}/mods", RegisterMod)
            .WithTags("Mods")
            .RequireRepoLevel(RepoMembershipLevel.Member);
    }


    public async Task<Results<Ok<ModDto>, BadRequest<CustomProblemDetails>>> RegisterMod(
        Guid repoId,
        RegisterModRequest request,
        ClaimsPrincipal claimsPrincipal,
        IStagedUploads stagedUploads,
        ApplicationDbContext dbContext,
        ITimeService timeService,
        IUnitOfWork unitOfWork,
        IRetentionUpkeep retentionUpkeep,
        CancellationToken cancellationToken)
    {
        if (RequestChecks.ModId(request.ModId, request.VersionId) is { } invalidId)
        {
            return TypedResults.BadRequest(invalidId);
        }

        if ((RequestChecks.OptionalVersionId(request.Placement.After) ?? RequestChecks.OptionalVersionId(request.Placement.Before)) is { } invalidPlacement)
        {
            return TypedResults.BadRequest(invalidPlacement);
        }

        var modId = new ModId(request.ModId);
        var versionId = new ModVersionId(request.VersionId);

        // Checked here rather than trusted, because every other member's client writes a file with
        // this name. See ModFileName for what "valid" means and why it is this strict.
        if (!ModFileName.IsValidFor(modId, request.FileName))
        {
            return TypedResults.BadRequest(Problems.InvalidModFileName(modId, request.FileName));
        }

        if (!Sha256Hex.IsValid(request.ContentHash))
        {
            return TypedResults.BadRequest(Problems.InvalidContentHash(request.ContentHash));
        }

        if (request.AttributesRevision < 0 || ModAttributeDto.ToModels(request.Attributes) is not { } attributes)
        {
            return TypedResults.BadRequest(Problems.InvalidModAttributes(modId, versionId));
        }

        var userId = claimsPrincipal.GetUserId();
        var context = await BlobLabelContext.ReadAsync(dbContext, new RepoId(repoId), userId, cancellationToken);
        var label = new ModBlobLabel(
            context.RepoId, context.RepoName, context.Game, context.AddedBy, context.AddedByName, timeService.Now(),
            modId, versionId, request.DisplayName, request.FileName);

        // Held until the registration commits; see IStorageMaintenance.DeleteReleasedModFileAsync. It also
        // keeps two registrations of the version from copying to its address at once.
        await using var fileLock = await dbContext.LockBlobAsync(StorageContainer.Mods, BlobNames.Mod(new RepoId(repoId), modId, versionId), cancellationToken);

        // The file has to be at its address before the version refers to it: claimed where it is there
        // already, or copied there from the upload. Its size is read off it rather than taken from the
        // request, and the hash the uploader recorded is the only account of the bytes there is - a
        // registration that disagrees with it would send every member's download after a hash the file
        // can never match.
        var uploadId = request.UploadId is Guid upload ? new UploadId(upload) : (UploadId?)null;
        var storing = await stagedUploads.StoreModAsync(new RepoId(repoId), modId, versionId, userId, uploadId, request.ContentHash, label, cancellationToken);

        switch (storing.Outcome)
        {
            case StagedUploadOutcome.Missing:
                return TypedResults.BadRequest(Problems.ModFileDoesNotExist(new RepoId(repoId), modId, versionId));
            case StagedUploadOutcome.HashMismatch:
                return TypedResults.BadRequest(Problems.ModContentHashMismatch(new RepoId(repoId), modId, versionId, request.ContentHash, storing.Blob!.RecordedContentHash));
            case StagedUploadOutcome.UploadChanged:
                return TypedResults.BadRequest(Problems.UploadChanged);
            case StagedUploadOutcome.UploadInvalid:
                throw new UnreachableException("A mod upload is only ever refused over its hash.");
        }

        var stored = storing.Blob!;

        var siblings = await dbContext.ModVersions.GetVersionsOfModAsync(new RepoId(repoId), modId, cancellationToken);

        if (siblings.FirstOrDefault(x => x.Id == versionId) is ModVersion existing)
        {
            return AnswerExisting(existing, request);
        }

        var after = request.Placement.After is null ? (ModVersionId?)null : new ModVersionId(request.Placement.After);
        var before = request.Placement.Before is null ? (ModVersionId?)null : new ModVersionId(request.Placement.Before);

        if (!ModVersionSequencer.CheckPlacementIsValid(siblings, after, before))
        {
            return TypedResults.BadRequest(Problems.VersionPlacementConflict(new RepoId(repoId), modId));
        }

        var timestamp = timeService.Now();

        var modVersion = new ModVersion()
        {
            RepoId = new RepoId(repoId),
            ModId = modId,
            Id = versionId,
            SequenceNumber = ModVersionSequencer.MakeRoomAt(siblings, after, before, timestamp),
            DisplayName = request.DisplayName,
            Description = request.Description,
            FileName = request.FileName,
            ContentHash = request.ContentHash,
            SizeBytes = stored.Length,
            Locked = request.Locked,
            Attributes = attributes,
            AttributesRevision = request.AttributesRevision,
            Created = timestamp,
            Updated = timestamp
        };

        dbContext.ModVersions.Add(modVersion);

        // The checks above read before they write, so a concurrent registration can slip between them.
        // The constraints are what decide, and their refusals are the same outcomes the checks give.
        try
        {
            await unitOfWork.CommitAsync(cancellationToken);
        }
        catch (DbUpdateException exception) when (exception.IsUniqueViolation(ModVersionConstraints.PrimaryKey))
        {
            dbContext.ChangeTracker.Clear();

            var concurrent = await dbContext.ModVersions.AsNoTracking()
                .FirstAsync(x => x.RepoId == new RepoId(repoId) && x.ModId == modId && x.Id == versionId, cancellationToken);

            return AnswerExisting(concurrent, request);
        }
        catch (DbUpdateException exception) when (exception.IsUniqueViolation(ModVersionConstraints.SequenceIndex) || exception is DbUpdateConcurrencyException)
        {
            return TypedResults.BadRequest(Problems.VersionPlacementConflict(new RepoId(repoId), modId));
        }

        // A new version moves the mod's window, which can take a version winding down out of it.
        await retentionUpkeep.ReleaseModsAsync(modVersion.RepoId, [modVersion.ModId], cancellationToken);

        return TypedResults.Ok(ModDto.FromModel(modVersion));
    }

    /// <summary>
    /// The same file registered already is a repeat of this registration, or the same one by somebody
    /// else, and is answered as a success. A different file under the same version is refused.
    /// </summary>
    private static Results<Ok<ModDto>, BadRequest<CustomProblemDetails>> AnswerExisting(ModVersion existing, RegisterModRequest request)
    {
        return existing.ContentHash == request.ContentHash && existing.FileName == request.FileName
            ? TypedResults.Ok(ModDto.FromModel(existing))
            : TypedResults.BadRequest(Problems.ModVersionAlreadyExists(existing.RepoId, existing.ModId, existing.Id));
    }


    /// <param name="UploadId">
    /// The upload to copy to the version's address, from the link it was uploaded over. Null where the
    /// file is already at the address, as <see cref="Problems.ProblemType.FileAlreadyPresent"/> reports.
    /// </param>
    /// <param name="FileName">
    /// What the archive is called on the importing machine, extension and all. The mod folder gets
    /// this name verbatim on every machine that applies a profile pinning this version, so it has to
    /// be a bare file name whose stem lower-cases to <paramref name="ModId"/>.
    /// </param>
    public record RegisterModRequest(
        string ModId,
        string VersionId,
        string DisplayName,
        string Description,
        string FileName,
        string ContentHash,
        bool Locked,
        ModVersionPlacement Placement,
        IEnumerable<ModAttributeDto> Attributes,
        int AttributesRevision,
        Guid? UploadId);
}
