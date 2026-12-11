namespace ModsDude.Server.Api.Dtos;

/// <summary>One registered version, named by its mod and version ids.</summary>
public record ModVersionRefDto(string ModId, string VersionId);
