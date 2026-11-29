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
using ModsDude.Server.Persistence.DbContexts;
using ModsDude.Server.Persistence.Extensions.EntityExtensions;

namespace ModsDude.Server.Api.Endpoints.Mods;

/// <summary>
/// Replaces a registered version's attributes with what a newer revision of the adapter reads from
/// the same file. Sent by a client's backfill, which reads the file from its content store.
/// </summary>
public class SetModVersionAttributesV1Endpoint : IEndpoint
{
    public RouteHandlerBuilder Map(IEndpointRouteBuilder builder)
    {
        return builder.MapPut("repos/{repoId:guid}/mods/{modId}/versions/{versionId}/attributes", SetAttributes)
            .WithTags("Mods")
            .RequireRepoLevel(RepoMembershipLevel.Member);
    }


    public record SetModVersionAttributesRequest(IEnumerable<ModAttributeDto> Attributes, int AttributesRevision);


    private static async Task<Results<Ok<ModDto>, BadRequest<CustomProblemDetails>>> SetAttributes(
        Guid repoId, string modId, string versionId,
        SetModVersionAttributesRequest request,
        ApplicationDbContext dbContext,
        ITimeService timeService,
        IUnitOfWork unitOfWork,
        CancellationToken cancellationToken)
    {
        if (RequestChecks.ModId(modId, versionId) is { } invalidId)
        {
            return TypedResults.BadRequest(invalidId);
        }

        var key = (Repo: new RepoId(repoId), Mod: new ModId(modId), Version: new ModVersionId(versionId));

        if (request.AttributesRevision < 0 || ModAttributeDto.ToModels(request.Attributes) is not { } attributes)
        {
            return TypedResults.BadRequest(Problems.InvalidModAttributes(key.Mod, key.Version));
        }

        var modVersion = await dbContext.ModVersions.GetAsync(key.Repo, key.Mod, key.Version, cancellationToken);
        if (modVersion is null)
        {
            return VersionNotFound(key.Repo, key.Mod, key.Version);
        }

        modVersion.SetAttributes(attributes, request.AttributesRevision, timeService.Now());

        try
        {
            await unitOfWork.CommitAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            // Another backfill replaced the same rows first. What it stored is the answer when it is
            // from this revision or a newer one; otherwise this set goes on top of it.
            dbContext.ChangeTracker.Clear();

            modVersion = await dbContext.ModVersions.GetAsync(key.Repo, key.Mod, key.Version, cancellationToken);
            if (modVersion is null)
            {
                return VersionNotFound(key.Repo, key.Mod, key.Version);
            }

            if (modVersion.AttributesRevision < request.AttributesRevision)
            {
                modVersion.SetAttributes(attributes, request.AttributesRevision, timeService.Now());
                await unitOfWork.CommitAsync(cancellationToken);
            }
        }

        return TypedResults.Ok(ModDto.FromModel(modVersion));
    }

    private static BadRequest<CustomProblemDetails> VersionNotFound(RepoId repoId, ModId modId, ModVersionId versionId)
    {
        return TypedResults.BadRequest(Problems.NotFound.With(x => x.Detail = $"No version '{versionId.Value}' of mod '{modId.Value}' found in repo '{repoId.Value}'"));
    }
}
