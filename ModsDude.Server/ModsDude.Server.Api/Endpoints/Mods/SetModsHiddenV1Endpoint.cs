using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using ModsDude.Server.Api.Authorization;
using ModsDude.Server.Api.Dtos;
using ModsDude.Server.Api.ErrorHandling;
using ModsDude.Server.Application.Dependencies;
using ModsDude.Server.Domain.Mods;
using ModsDude.Server.Domain.RepoMemberships;
using ModsDude.Server.Domain.Repos;
using ModsDude.Server.Persistence.DbContexts;
using ModsDude.Server.Persistence.Extensions.EntityExtensions;

namespace ModsDude.Server.Api.Endpoints.Mods;

/// <summary>
/// Hides or shows registered versions for everyone in the repo. The request sets a state, so a repeat
/// gives the same outcome, and versions deleted meanwhile are skipped.
/// </summary>
public class SetModsHiddenV1Endpoint : IEndpoint
{
    public const int MaximumVersions = 500;

    private const int _attempts = 3;


    public RouteHandlerBuilder Map(IEndpointRouteBuilder builder)
    {
        return builder.MapPut("repos/{repoId:guid}/mods/hidden", SetHidden)
            .WithTags("Mods")
            .RequireRepoLevel(RepoMembershipLevel.Member);
    }


    private static async Task<Results<Ok, BadRequest<CustomProblemDetails>>> SetHidden(
        Guid repoId,
        SetModsHiddenRequest request,
        ApplicationDbContext dbContext,
        TimeProvider time,
        IUnitOfWork unitOfWork,
        CancellationToken cancellationToken)
    {
        var requested = request.Versions.ToList();

        if (requested.Count > MaximumVersions)
        {
            return TypedResults.BadRequest(Problems.BatchTooLarge(requested.Count, MaximumVersions));
        }

        foreach (var version in requested)
        {
            if (RequestChecks.ModId(version.ModId, version.VersionId) is { } invalidId)
            {
                return TypedResults.BadRequest(invalidId);
            }
        }

        var keys = requested
            .Select(x => (new ModId(x.ModId), new ModVersionId(x.VersionId)))
            .Distinct()
            .ToList();

        for (var attempt = 1; ; attempt++)
        {
            var versions = await dbContext.ModVersions.GetVersionsAsync(new RepoId(repoId), keys, cancellationToken);
            var now = time.GetUtcNow();

            foreach (var version in versions)
            {
                version.SetHidden(request.Hidden, now);
            }

            try
            {
                await unitOfWork.CommitAsync(cancellationToken);

                return TypedResults.Ok();
            }
            catch (DbUpdateConcurrencyException) when (attempt < _attempts)
            {
                // A version was deleted between the read and the write. Read again without it.
                dbContext.ChangeTracker.Clear();
            }
        }
    }


    public record SetModsHiddenRequest(IEnumerable<ModVersionRefDto> Versions, bool Hidden);
}
