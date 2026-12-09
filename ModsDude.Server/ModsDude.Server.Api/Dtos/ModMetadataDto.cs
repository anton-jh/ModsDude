using ModsDude.Server.Api.ErrorHandling;
using ModsDude.Server.Domain.Mods;

namespace ModsDude.Server.Api.Dtos;

/// <summary>What the adapter reads from a mod file, replaced as one unit.</summary>
/// <param name="Dependencies">Mod ids of the other mods this one declares it needs.</param>
/// <param name="Revision">Which version of the adapter's reading logic read it.</param>
public record ModMetadataDto(
    IEnumerable<ModAttributeDto> Attributes,
    IEnumerable<string> Dependencies,
    int Revision)
{
    /// <summary>The refusal for metadata a version of <paramref name="modId"/> cannot take, or null.</summary>
    public CustomProblemDetails? Check(ModId modId, ModVersionId versionId)
    {
        if (Revision < 0)
        {
            return Problems.InvalidModMetadataRevision(Revision);
        }

        if (!ModVersion.CheckAttributesAreValid(ToAttributes()))
        {
            return Problems.InvalidModAttributes(modId, versionId);
        }

        if (!(Dependencies ?? []).All(ModId.IsValid) || !ModVersion.CheckDependenciesAreValid(modId, ToDependencies()))
        {
            return Problems.InvalidModDependencies(modId, versionId);
        }

        return null;
    }

    public IReadOnlyList<ModAttribute> ToAttributes() => [.. (Attributes ?? []).Select(x => new ModAttribute(x.Key, x.Value))];

    /// <summary>Call <see cref="Check"/> first; an invalid mod id throws.</summary>
    public IReadOnlyList<ModId> ToDependencies() => [.. (Dependencies ?? []).Select(x => new ModId(x))];
}
