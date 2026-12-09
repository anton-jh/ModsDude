namespace ModsDude.Server.Domain.Mods;

public class ModDependency(ModId modId)
{
    public ModId ModId { get; init; } = modId;
}
