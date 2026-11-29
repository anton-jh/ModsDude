using ModsDude.Server.Domain.Mods;

namespace ModsDude.Server.Api.Dtos;

public record ModAttributeDto(string Key, string? Value)
{
    /// <summary>The set as the domain takes it, or null where <see cref="ModVersion.CheckAttributesAreValid"/> refuses it.</summary>
    public static IReadOnlyList<ModAttribute>? ToModels(IEnumerable<ModAttributeDto>? dtos)
    {
        var attributes = (dtos ?? []).Select(x => new ModAttribute(x.Key, x.Value)).ToList();

        return ModVersion.CheckAttributesAreValid(attributes) ? attributes : null;
    }

    public static ModAttributeDto FromModel(ModAttribute model)
    {
        return new ModAttributeDto(model.Key, model.Value);
    }
};
