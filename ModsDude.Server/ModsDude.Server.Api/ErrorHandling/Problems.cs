using ModsDude.Server.Api.Dtos;
using ModsDude.Server.Domain.Invites;
using ModsDude.Server.Domain.Mods;
using ModsDude.Server.Domain.Profiles;
using ModsDude.Server.Domain.RepoMemberships;
using ModsDude.Server.Domain.Repos;
using ModsDude.Server.Domain.Savegames;
using ModsDude.Server.Domain.Users;
using System.Diagnostics;
using System.Runtime.Serialization;
using System.Text.Json.Serialization;

namespace ModsDude.Server.Api.ErrorHandling;

public static class Problems
{
    private const string _typeBaseUri = "https://server.modsdude.com/api/problems/";


    public static CustomProblemDetails NameTaken(string name) => new()
    {
        Type = ProblemType.NameTaken,
        Title = "Name taken",
        Detail = $"A resource with the name '{name}' already exists.",
    };

    public static CustomProblemDetails NotFound => new()
    {
        Type = ProblemType.NotFound,
        Title = "Not found",
        Detail = $"The requested resource does not exist."
    };

    public static CustomProblemDetails ModPinnedTwice(ModId modId) => new()
    {
        Type = ProblemType.ModPinnedTwice,
        Title = "A mod is pinned twice",
        Detail = $"The mod list pins mod '{modId.Value}' more than once. A profile pins each mod at exactly one version."
    };

    /// <summary>
    /// The save was based on a revision that is no longer the head - somebody else saved the profile
    /// while this one was being edited. <paramref name="head"/> is carried so the client can say what
    /// it is now rather than only that it is not what was sent.
    /// </summary>
    public static CustomProblemDetails ProfileRevisionStale(ProfileId profileId, RevisionNumber basedOn, RevisionNumber head) => new()
    {
        Type = ProblemType.ProfileRevisionStale,
        Title = "The profile changed while you were editing it",
        Detail = $"This save is based on revision {basedOn.Value} of profile '{profileId.Value}', which is now at revision {head.Value}. Reload the mod list and save again."
    };

    /// <summary>
    /// The check-in was built on a snapshot that is no longer the head - somebody took the save over
    /// and checked in while this one was being played. <paramref name="head"/> is carried so the
    /// client can say what it is now, and so the user can decide to force past it: forcing is
    /// allowed, and records the fork rather than hiding it.
    /// </summary>
    public static CustomProblemDetails SavegameSnapshotStale(SavegameId savegameId, SavegameSnapshotNumber basedOn, SavegameSnapshotNumber head) => new()
    {
        Type = ProblemType.SavegameSnapshotStale,
        Title = "The savegame changed while you were playing it",
        Detail = $"This check-in is based on snapshot {basedOn.Value} of savegame '{savegameId.Value}', which is now at snapshot {head.Value}. Somebody else checked in while you were away."
    };

    /// <summary>
    /// The check-in asked about is not the caller's latest recorded one on this savegame: it never
    /// arrived, or a later check-in or restore of theirs has replaced the record.
    /// </summary>
    public static CustomProblemDetails SavegameCheckInUnknown(SavegameId savegameId, Guid requestId) => new()
    {
        Type = ProblemType.SavegameCheckInUnknown,
        Title = "No such check-in",
        Detail = $"Check-in '{requestId}' is not your latest recorded check-in of savegame '{savegameId.Value}'."
    };

    /// <summary>
    /// Two people took the same savegame in the same instant, and the one-open-claim index let
    /// exactly one through. Taking a save from somebody is allowed; taking it from two people at
    /// once is not a state the log can represent.
    /// </summary>
    public static CustomProblemDetails SavegameCheckoutConflict(SavegameId savegameId) => new()
    {
        Type = ProblemType.SavegameCheckoutConflict,
        Title = "Somebody took the savegame at the same moment",
        Detail = $"Savegame '{savegameId.Value}' was claimed by somebody else while this request was being made. Reload and decide again."
    };

    /// <summary>
    /// A savegame either follows a mod list or it does not, and a revision number is only readable
    /// against the profile that issued it. Refused here rather than at the check constraint behind
    /// it, so the answer names the pair rather than an index.
    /// </summary>
    public static CustomProblemDetails SavegameProfileNotPaired => new()
    {
        Type = ProblemType.SavegameProfileNotPaired,
        Title = "A profile and a revision go together",
        Detail = "Send both a profile and the revision the save was played on, or neither - a savegame with no mod list records no revision."
    };

    /// <summary>
    /// Somebody checked in or restored since the caller looked, so the snapshot it meant to write into a
    /// slot is no longer the head.
    /// </summary>
    public static CustomProblemDetails SavegameHeadMoved(SavegameId savegameId, int expected, SavegameSnapshotNumber head) => new()
    {
        Type = ProblemType.SavegameHeadMoved,
        Title = "The savegame changed",
        Detail = $"Savegame '{savegameId.Value}' is at snapshot {head.Value}, not {expected}. Reload and decide again."
    };

    /// <summary>
    /// Somebody other than the holder the caller saw has the claim now, and taking it from them is a
    /// decision nobody was asked to make.
    /// </summary>
    public static CustomProblemDetails SavegameClaimChanged(SavegameId savegameId, SavegameCheckoutDto holder) => new()
    {
        Type = ProblemType.SavegameClaimChanged,
        Title = "Somebody else took the savegame",
        Detail = $"Savegame '{savegameId.Value}' is checked out to {holder.User.DisplayName}, which the request did not expect. Reload and decide again.",
        Holder = holder
    };

    public static CustomProblemDetails SavegameNotCheckedOut(SavegameId savegameId) => new()
    {
        Type = ProblemType.SavegameNotCheckedOut,
        Title = "Nobody has this savegame checked out",
        Detail = $"Savegame '{savegameId.Value}' has no open checkout, so there is none to renew or give back."
    };

    /// <summary>
    /// A check-in that keeps playing would take the claim from whoever holds it now. Taking it is
    /// allowed, but only once the person has been asked, so the holder comes with the refusal.
    /// </summary>
    public static CustomProblemDetails SavegameClaimHeldByOther(SavegameId savegameId, SavegameCheckoutDto holder) => new()
    {
        Type = ProblemType.SavegameClaimHeldByOther,
        Title = "Somebody else has this savegame checked out",
        Detail = $"Savegame '{savegameId.Value}' is checked out to {holder.User.DisplayName}. Check in again agreeing to take it over to keep playing.",
        Holder = holder
    };

    /// <summary>
    /// The content hash is a blob path segment, so an unparseable one has to be refused at the
    /// boundary rather than carried inward. The storage layer validates the same value on its way to
    /// building a blob name, but it throws, and the caller would get a generic
    /// <see cref="ProblemType.InvalidRequest"/> instead of this. Reuses <see cref="ProblemType.InvalidHash"/>
    /// rather than minting a savegame-specific type: it is the same fact about the same kind of
    /// value, and every problem type is a wire contract the generated client has to learn.
    /// </summary>
    public static CustomProblemDetails InvalidSavegameContentHash(string contentHash) => new()
    {
        Type = ProblemType.InvalidHash,
        Title = "Not a valid savegame address",
        Detail = $"'{contentHash}' is not a lowercase hex SHA-256."
    };

    public static CustomProblemDetails SavegameFileDoesNotExist(RepoId repoId, SavegameId savegameId, string contentHash) => new()
    {
        Type = ProblemType.FileNotFound,
        Title = "Cannot find file for savegame snapshot",
        Detail = $"Nothing is stored for repo '{repoId.Value}', savegame '{savegameId.Value}' at content hash '{contentHash}'."
    };

    public static CustomProblemDetails InsufficientRepoAccess(RepoMembershipLevel minimumLevel)
    {
        var levelText =
            minimumLevel == RepoMembershipLevel.Guest ? "Guest" :
            minimumLevel == RepoMembershipLevel.Member ? "Member" :
            minimumLevel == RepoMembershipLevel.Admin ? "Admin" :
            throw new UnreachableException();

        return new()
        {
            Type = ProblemType.InsufficientRepoAccess,
            Title = "Insufficient Repo access",
            Detail = $"The operation requires a Repo membership level of '{levelText}' or greater."
        };
    }

    public static CustomProblemDetails NotTrusted => new()
    {
        Type = ProblemType.NotTrusted,
        Title = "Not trusted",
        Detail = "The operation requires a trusted user."
    };

    /// <summary>
    /// Returned at 401, and only ever for a caller the server cannot identify — a token carrying no
    /// usable <c>sub</c>, or one whose subject has no user row. Everything reached through
    /// <see cref="AuthorizationResultExtensions.MapToForbidden(Application.Authorization.AuthorizationResult?)"/>
    /// is a 403 instead: the endpoint group requires authentication, so a request that reaches a
    /// handler at all has already proved who it is and can only be refused for what it may do.
    /// </summary>
    public static CustomProblemDetails NotAuthenticated => new()
    {
        Type = ProblemType.NotAuthenticated,
        Title = "Not authenticated",
        Detail = "The request carries no identity this server can act on."
    };

    /// <param name="clientBuild">Null where the request carried no readable build number.</param>
    public static CustomProblemDetails ClientBuildMismatch(int? clientBuild, int serverBuild) => new()
    {
        Type = ProblemType.ClientBuildMismatch,
        Title = "The client does not match the server",
        Detail = $"This server is build {serverBuild} and only accepts requests from the same build of the client; "
            + $"this request came from {(clientBuild is int build ? $"build {build}" : "an unknown build")}.",
        ClientBuild = clientBuild,
        ServerBuild = serverBuild
    };

    /// <summary>
    /// Returned at 403 for every API request from a blocked user, before any endpoint runs.
    /// </summary>
    public static CustomProblemDetails UserBlocked => new()
    {
        Type = ProblemType.UserBlocked,
        Title = "User blocked",
        Detail = "This account is blocked from using the server."
    };

    public static CustomProblemDetails ProfileChanged => new()
    {
        Type = ProblemType.ProfileChanged,
        Title = "Profile changed",
        Detail = "Somebody else changed the profile since this change was made against it. Reload it and try again."
    };

    public static CustomProblemDetails SavegameChanged => new()
    {
        Type = ProblemType.SavegameChanged,
        Title = "Savegame changed",
        Detail = "Somebody else changed the savegame since this change was made against it. Reload it and try again."
    };

    public static CustomProblemDetails RepoChanged => new()
    {
        Type = ProblemType.RepoChanged,
        Title = "Repo changed",
        Detail = "The repo changed while this request was handled. Reload it and try again."
    };

    public static CustomProblemDetails CannotDemoteOnlyAdmin => new()
    {
        Type = ProblemType.CannotDemoteOnlyAdmin,
        Title = "Cannot demote last admin",
        Detail = "You cannot demote the only admin of the repo."
    };

    public static CustomProblemDetails UnconfirmedCannotBeAdmin => new()
    {
        Type = ProblemType.UnconfirmedCannotBeAdmin,
        Title = "Email not confirmed",
        Detail = "Only a user who has confirmed their email can be an admin."
    };

    /// <summary>Every tag under the name is taken, by other users or by other repos.</summary>
    public static CustomProblemDetails NoFreeTag => new()
    {
        Type = ProblemType.NoFreeTag,
        Title = "Name taken",
        Detail = "Too many have this name. Choose another."
    };

    public static CustomProblemDetails CannotKickOnlyAdmin => new()
    {
        Type = ProblemType.CannotKickOnlyAdmin,
        Title = "Cannot kick last admin",
        Detail = "You cannot kick the only admin of the repo."
    };

    public static CustomProblemDetails ModVersionAlreadyExists(RepoId repoId, ModId modId, ModVersionId modVersionId) => new()
    {
        Type = ProblemType.AlreadyExists,
        Title = "The mod version already exists",
        Detail = $"Repo '{repoId.Value}' already contains a mod version '{modVersionId.Value}' in mod '{modId.Value}'."
    };

    public static CustomProblemDetails ModFileDoesNotExist(RepoId repoId, ModId modId, ModVersionId modVersionId) => new()
    {
        Type = ProblemType.FileNotFound,
        Title = "Cannot find file for mod version",
        Detail = $"Cannot find file for repo '{repoId.Value}', mod '{modId.Value}' and version '{modVersionId.Value}'."
    };

    public static CustomProblemDetails InvalidModFileName(ModId modId, string? fileName) => new()
    {
        Type = ProblemType.InvalidModFileName,
        Title = "Not a usable mod file name",
        Detail = $"'{fileName}' cannot be the file name of mod '{modId.Value}'. It has to be a bare file name - no path separator, no traversal, nothing a path normalizer would rewrite - whose stem lower-cases to the mod id."
    };

    public static CustomProblemDetails ImageDoesNotExist(string hash) => new()
    {
        Type = ProblemType.FileNotFound,
        Title = "Cannot find image",
        Detail = $"Nothing is stored at image address '{hash}'."
    };

    /// <summary>
    /// The version is registered, so the client has nothing left to do for it — a success for the
    /// import flow, and the case a teammate registering the same version concurrently produces.
    /// </summary>
    public static CustomProblemDetails ModVersionAlreadyRegistered(RepoId repoId, ModId modId, ModVersionId modVersionId) => new()
    {
        Type = ProblemType.AlreadyRegistered,
        Title = "The mod version is already registered",
        Detail = $"Repo '{repoId.Value}' already contains a mod version '{modVersionId.Value}' in mod '{modId.Value}'."
    };

    /// <summary>
    /// An unregistered blob is already at the address, so no upload link can be minted — but the
    /// registration the blob is missing can still be made. <paramref name="contentHash"/> is what
    /// makes that safe: matching it means this is the client's own file, copied into place by a
    /// registration that never committed, and
    /// registering describes the bytes that are really there, differing means an id/version
    /// collision between two different builds, which must be reported rather than registered over.
    /// It is <c>null</c> only when the blob predates the metadata being recorded, in which case the
    /// client has established nothing and must not register.
    /// </summary>
    public static CustomProblemDetails ModFileAlreadyPresent(RepoId repoId, ModId modId, ModVersionId modVersionId, string? contentHash) => new()
    {
        Type = ProblemType.FileAlreadyPresent,
        Title = "A file for the mod version is already stored",
        Detail = $"A file for repo '{repoId.Value}', mod '{modId.Value}' and version '{modVersionId.Value}' is already stored, but no version is registered against it.",
        ContentHash = contentHash
    };

    public static CustomProblemDetails ModFileAwaitingDeletion(RepoId repoId, ModId modId, ModVersionId modVersionId) => new()
    {
        Type = ProblemType.FileAwaitingDeletion,
        Title = "The file of a deleted mod version is still stored",
        Detail = $"The file of deleted version '{modVersionId.Value}' of mod '{modId.Value}' in repo '{repoId.Value}' can't be deleted yet, so the version can't be uploaded again for now."
    };

    /// <summary>A stored file kept changing while the server marked it as about to be used. Asking again later can succeed.</summary>
    public static CustomProblemDetails FileBusy => new()
    {
        Type = ProblemType.FileBusy,
        Title = "The file is busy",
        Detail = "A stored file kept changing while the server was using it."
    };

    public static CustomProblemDetails ModVersionInUse(RepoId repoId, ModId modId, ModVersionId modVersionId) => new()
    {
        Type = ProblemType.ModInUse,
        Title = "The mod version is used by a profile",
        Detail = $"Version '{modVersionId.Value}' of mod '{modId.Value}' cannot be deleted from repo '{repoId.Value}' while a profile depends on it."
    };

    public static CustomProblemDetails ModInUse(RepoId repoId, ModId modId) => new()
    {
        Type = ProblemType.ModInUse,
        Title = "The mod is used by a profile",
        Detail = $"Mod '{modId.Value}' cannot be deleted from repo '{repoId.Value}' while a profile depends on one of its versions."
    };

    public static CustomProblemDetails CannotDeleteOnlyModVersion(RepoId repoId, ModId modId, ModVersionId modVersionId) => new()
    {
        Type = ProblemType.CannotDeleteOnlyModVersion,
        Title = "Cannot delete the only version of a mod",
        Detail = $"Version '{modVersionId.Value}' is the only version of mod '{modId.Value}' in repo '{repoId.Value}'. Delete the mod instead."
    };

    public static CustomProblemDetails ImageHashMismatch(string expectedHash, string actualHash) => new()
    {
        Type = ProblemType.HashMismatch,
        Title = "The uploaded bytes do not hash to the address",
        Detail = $"The upload addressed '{expectedHash}' but the bytes hash to '{actualHash}'."
    };

    public static CustomProblemDetails InvalidImageHash(string hash) => new()
    {
        Type = ProblemType.InvalidHash,
        Title = "Not a valid image address",
        Detail = $"'{hash}' is not a lowercase hex SHA-256."
    };

    public static CustomProblemDetails InvalidModId(string? modId) => new()
    {
        Type = ProblemType.InvalidModId,
        Title = "Not a valid mod id",
        Detail = $"'{modId}' is not a valid mod id."
    };

    public static CustomProblemDetails InvalidModVersionId(string? versionId) => new()
    {
        Type = ProblemType.InvalidModVersionId,
        Title = "Not a valid mod version",
        Detail = $"'{versionId}' is not a valid mod version."
    };

    public static CustomProblemDetails ModContentHashMismatch(RepoId repoId, ModId modId, ModVersionId versionId, string claimed, string? recorded) => new()
    {
        Type = ProblemType.HashMismatch,
        Title = "The content hash does not match the stored file",
        Detail = $"Version '{versionId.Value}' of mod '{modId.Value}' in repo '{repoId.Value}' claims '{claimed}', but the stored file records '{recorded ?? "nothing"}'."
    };

    /// <summary>The upload changed or went while it was being copied into place. Uploading again can succeed.</summary>
    public static CustomProblemDetails UploadChanged => new()
    {
        Type = ProblemType.UploadChanged,
        Title = "The upload changed",
        Detail = "The uploaded file changed or went while the server was storing it."
    };

    public static CustomProblemDetails SavegameUploadInvalid(long sizeBytes, long uploadedBytes, string? recordedHash) => new()
    {
        Type = ProblemType.UploadInvalid,
        Title = "The upload is not the savegame described",
        Detail = $"The savegame was described as {sizeBytes} bytes, and the upload is {uploadedBytes} bytes and records content hash '{recordedHash ?? "nothing"}'."
    };

    public static CustomProblemDetails InvalidContentHash(string? contentHash) => new()
    {
        Type = ProblemType.InvalidHash,
        Title = "Not a valid content hash",
        Detail = $"'{contentHash}' is not a lowercase hex SHA-256."
    };

    public static CustomProblemDetails InvalidImageFormat => new()
    {
        Type = ProblemType.InvalidImageFormat,
        Title = "Not a WebP image",
        Detail = "Images are stored as WebP only."
    };

    public static CustomProblemDetails InvalidName(string? name, int maximumLength) => new()
    {
        Type = ProblemType.InvalidName,
        Title = "Not a valid name",
        Detail = $"'{name}' is not a valid name. A name cannot be empty, longer than {maximumLength} characters, or hold control characters."
    };

    public static CustomProblemDetails InvalidLabel(string? label, int maximumLength) => new()
    {
        Type = ProblemType.InvalidLabel,
        Title = "Not a valid label",
        Detail = $"'{label}' is not a valid label. A label cannot be longer than {maximumLength} characters."
    };

    public static CustomProblemDetails InvalidGameKey(string? gameKey) => new()
    {
        Type = ProblemType.InvalidGameKey,
        Title = "Not a valid game",
        Detail = $"'{gameKey}' is not a valid game key."
    };

    /// <summary>
    /// A request the server could not read: malformed JSON, a value of the wrong type, an enum name it
    /// does not know, or a value the domain refused. Written by the exception handler, so no endpoint
    /// declares it.
    /// </summary>
    public static CustomProblemDetails InvalidRequest(string detail) => new()
    {
        Type = ProblemType.InvalidRequest,
        Title = "Invalid request",
        Detail = detail
    };

    /// <summary>Something failed that no endpoint expected. Written by the exception handler.</summary>
    public static CustomProblemDetails Unexpected => new()
    {
        Type = ProblemType.Unexpected,
        Title = "Unexpected error",
        Detail = "The server failed to handle the request."
    };

    public static CustomProblemDetails InvalidFileSize(long sizeBytes) => new()
    {
        Type = ProblemType.InvalidFileSize,
        Title = "Not a valid file size",
        Detail = $"{sizeBytes} is not a valid file size in bytes."
    };

    public static CustomProblemDetails InvalidImageSet(RepoId repoId, ModId modId, ModVersionId modVersionId) => new()
    {
        Type = ProblemType.InvalidImageSet,
        Title = "The image references do not describe a coherent gallery",
        Detail = $"The images offered for version '{modVersionId.Value}' of mod '{modId.Value}' in repo '{repoId.Value}' contain more than one icon of a rendition, or two images of a kind at the same rendition and position."
    };

    public static CustomProblemDetails InvalidModAttributes(ModId modId, ModVersionId modVersionId) => new()
    {
        Type = ProblemType.InvalidModAttributes,
        Title = "The attributes do not fit a mod version",
        Detail = $"The attributes offered for version '{modVersionId.Value}' of mod '{modId.Value}' are more than {ModVersion.MaximumAttributes}, or have a key that is blank or longer than {ModAttribute.MaximumKeyLength} characters, or a value longer than {ModAttribute.MaximumValueLength}."
    };

    public static CustomProblemDetails InvalidModDependencies(ModId modId, ModVersionId modVersionId) => new()
    {
        Type = ProblemType.InvalidModDependencies,
        Title = "The dependencies do not fit a mod version",
        Detail = $"The dependencies offered for version '{modVersionId.Value}' of mod '{modId.Value}' are more than {ModVersion.MaximumDependencies}, or contain an invalid mod id, a repeat, or the mod itself."
    };

    public static CustomProblemDetails InvalidModMetadataRevision(int revision) => new()
    {
        Type = ProblemType.InvalidModMetadataRevision,
        Title = "Not a valid metadata revision",
        Detail = $"'{revision}' is not a valid metadata revision. It must be 0 or more."
    };

    /// <summary>
    /// The head snapshot is what a check-out hands people, so a savegame whose current snapshot is
    /// missing is a savegame nobody can play. Deleting the savegame itself is a different act.
    /// </summary>
    public static CustomProblemDetails CannotDeleteHeadSavegameSnapshot(SavegameId savegameId, SavegameSnapshotNumber number) => new()
    {
        Type = ProblemType.CannotDeleteHeadSavegameSnapshot,
        Title = "Cannot delete a savegame's current snapshot",
        Detail = $"Snapshot {number.Value} is the current snapshot of savegame '{savegameId.Value}'. Check in or restore another snapshot first, or delete the whole savegame."
    };

    /// <summary>
    /// Permanent deletion is reached from the archive and nowhere else. Archiving first is what
    /// makes it a second, deliberate act rather than a click away from a list somebody is browsing.
    /// </summary>
    public static CustomProblemDetails NotArchived(string what, Guid id) => new()
    {
        Type = ProblemType.NotArchived,
        Title = "It has not been archived",
        Detail = $"{what} '{id}' has to be archived before it can be permanently deleted."
    };

    /// <summary>
    /// The ignored list overlaps what the profile pins. A pinned mod cannot also be ignored, and the
    /// client resolves it before it asks, so reaching this is a client that has fallen out of step -
    /// refused rather than quietly dropped, because dropping would hide the disagreement.
    /// </summary>
    public static CustomProblemDetails IgnoredModPinned(IReadOnlyCollection<ModId> modIds) => new()
    {
        Type = ProblemType.IgnoredModPinned,
        Title = "A pinned mod cannot be ignored",
        Detail = $"The profile pins {string.Join(", ", modIds.Take(5).Select(x => $"'{x.Value}'"))}{(modIds.Count > 5 ? $" and {modIds.Count - 5} more" : "")}, so {(modIds.Count == 1 ? "it cannot" : "they cannot")} also be ignored."
    };

    public static CustomProblemDetails BatchTooLarge(int size, int maximum) => new()
    {
        Type = ProblemType.BatchTooLarge,
        Title = "Too many items in one request",
        Detail = $"The request carries {size} items; at most {maximum} are accepted at a time."
    };

    public static CustomProblemDetails UnknownModHubGame(string game) => new()
    {
        Type = ProblemType.UnknownModHubGame,
        Title = "Not a game ModHub is crawled for",
        Detail = $"'{game}' is not one of the ModHub games this server keeps track of."
    };

    public static CustomProblemDetails UnknownAdapter(string? adapterId) => new()
    {
        Type = ProblemType.UnknownAdapter,
        Title = "Unknown game adapter",
        Detail = $"'{adapterId}' is not a game adapter this server knows."
    };

    public static CustomProblemDetails InvalidCursor(string cursor) => new()
    {
        Type = ProblemType.InvalidCursor,
        Title = "Not a valid pagination cursor",
        Detail = $"'{cursor}' is not a cursor this endpoint issued. Restart the listing without one."
    };

    public static CustomProblemDetails UserAlreadyMember(RepoId repoId, UserId userId) => new()
    {
        Type = ProblemType.UserAlreadyMember,
        Title = "User is already a member of this repo",
        Detail = $"User '{userId.Value}' is already a member of '{repoId.Value}'."
    };

    public static CustomProblemDetails VersionPlacementConflict(RepoId repoId, ModId modId) => new()
    {
        Type = ProblemType.VersionPlacementConflict,
        Title = "Version placement no longer matches the ordering",
        Detail = $"The requested placement for a version of mod '{modId.Value}' in repo '{repoId.Value}' no longer matches the version order. Refetch the mod's versions, recompute the placement and retry."
    };

    public static CustomProblemDetails InviteNotFound => new()
    {
        Type = ProblemType.InviteNotFound,
        Title = "No such invite",
        Detail = "No such invite code."
    };

    public static CustomProblemDetails InviteNotUsable(InviteStatus status)
    {
        var reason = status switch
        {
            InviteStatus.Expired => "This invite has expired.",
            InviteStatus.Exhausted => "This invite has no uses left.",
            InviteStatus.Revoked => "This invite has been revoked.",
            InviteStatus.InviterLostAccess => "The person who made this invite can no longer invite at its level.",
            _ => throw new UnreachableException("An active invite is usable")
        };

        return new()
        {
            Type = ProblemType.InviteNotUsable,
            Title = "Invite no longer works",
            Detail = reason + " Ask for a new one."
        };
    }

    public static CustomProblemDetails InviteCodeNotYours => new()
    {
        Type = ProblemType.InviteCodeNotYours,
        Title = "Not your invite",
        Detail = "Only the person who made an invite can read its code."
    };

    public static CustomProblemDetails InviteRedemptionConflict => new()
    {
        Type = ProblemType.InviteRedemptionConflict,
        Title = "The invite changed while you were joining",
        Detail = "Somebody else used or revoked this invite at the same moment. Try again."
    };

    public static CustomProblemDetails InviteChanged => new()
    {
        Type = ProblemType.InviteChanged,
        Title = "Invite changed",
        Detail = "Somebody else changed the invite at the same moment. Reload it and try again."
    };

    public static CustomProblemDetails InviteCannotGrantAdmin => new()
    {
        Type = ProblemType.InviteCannotGrantAdmin,
        Title = "An invite cannot grant Admin",
        Detail = "A code can travel further than it was meant to. Invite at Member or Guest, then promote the person once they are in."
    };

    public static CustomProblemDetails InvalidInviteLimits(string detail) => new()
    {
        Type = ProblemType.InvalidInviteLimits,
        Title = "Invite limits do not make sense",
        Detail = detail
    };

    public static CustomProblemDetails TrustCodeNotFound => new()
    {
        Type = ProblemType.TrustCodeNotFound,
        Title = "No such trust code",
        Detail = "No such trust code."
    };

    public static CustomProblemDetails TrustCodeNotUsable(TrustCodeStatus status)
    {
        var reason = status switch
        {
            TrustCodeStatus.Expired => "This trust code has expired.",
            TrustCodeStatus.Redeemed => "This trust code has already been used.",
            TrustCodeStatus.Revoked => "This trust code has been revoked.",
            _ => throw new UnreachableException("An active trust code is usable")
        };

        return new()
        {
            Type = ProblemType.TrustCodeNotUsable,
            Title = "Trust code no longer works",
            Detail = reason + " Ask for a new one."
        };
    }

    public static CustomProblemDetails TrustCodeRedemptionConflict => new()
    {
        Type = ProblemType.TrustCodeRedemptionConflict,
        Title = "The trust code changed while you were redeeming it",
        Detail = "Somebody else used or revoked this trust code at the same moment."
    };

    public static CustomProblemDetails InvalidDisplayName(string detail) => new()
    {
        Type = ProblemType.InvalidDisplayName,
        Title = "Not a usable name",
        Detail = detail
    };

    /// <summary>
    /// A savegame follows the profile, or a snapshot of one was played on a revision of it. Either
    /// makes the profile undeletable - the same bargain as a pinned mod version one aggregate down,
    /// and reported here rather than left to surface as a foreign key violation.
    /// </summary>
    public static CustomProblemDetails ProfileInUseBySavegame(RepoId repoId, ProfileId profileId) => new()
    {
        Type = ProblemType.ProfileInUseBySavegame,
        Title = "The profile is used by a savegame",
        Detail = $"Profile '{profileId.Value}' cannot be deleted from repo '{repoId.Value}' while a savegame follows it or was played on one of its revisions."
    };


    /// <summary>
    /// Every member carries the same URI twice, and both are load bearing.
    /// <see cref="EnumMemberAttribute"/> is what NJsonSchema writes into the OpenAPI document, and
    /// therefore what the generated client expects; System.Text.Json ignores it and only honours
    /// <see cref="JsonStringEnumMemberNameAttribute"/>. With only the first, the wire value is the
    /// bare member name and no client can match it against the schema it was generated from.
    /// </summary>
    public enum ProblemType
    {
        [EnumMember(Value = _typeBaseUri + "name-taken")]
        [JsonStringEnumMemberName(_typeBaseUri + "name-taken")]
        NameTaken,

        [EnumMember(Value = _typeBaseUri + "not-found")]
        [JsonStringEnumMemberName(_typeBaseUri + "not-found")]
        NotFound,

        [EnumMember(Value = _typeBaseUri + "mod-pinned-twice")]
        [JsonStringEnumMemberName(_typeBaseUri + "mod-pinned-twice")]
        ModPinnedTwice,

        [EnumMember(Value = _typeBaseUri + "insufficient-repo-access")]
        [JsonStringEnumMemberName(_typeBaseUri + "insufficient-repo-access")]
        InsufficientRepoAccess,

        [EnumMember(Value = _typeBaseUri + "not-trusted")]
        [JsonStringEnumMemberName(_typeBaseUri + "not-trusted")]
        NotTrusted,

        [EnumMember(Value = _typeBaseUri + "not-authenticated")]
        [JsonStringEnumMemberName(_typeBaseUri + "not-authenticated")]
        NotAuthenticated,

        [EnumMember(Value = _typeBaseUri + "cannot-kick-only-admin")]
        [JsonStringEnumMemberName(_typeBaseUri + "cannot-kick-only-admin")]
        CannotKickOnlyAdmin,

        [EnumMember(Value = _typeBaseUri + "cannot-demote-only-admin")]
        [JsonStringEnumMemberName(_typeBaseUri + "cannot-demote-only-admin")]
        CannotDemoteOnlyAdmin,

        [EnumMember(Value = _typeBaseUri + "unconfirmed-cannot-be-admin")]
        [JsonStringEnumMemberName(_typeBaseUri + "unconfirmed-cannot-be-admin")]
        UnconfirmedCannotBeAdmin,

        [EnumMember(Value = _typeBaseUri + "no-free-tag")]
        [JsonStringEnumMemberName(_typeBaseUri + "no-free-tag")]
        NoFreeTag,

        [EnumMember(Value = _typeBaseUri + "already-exists")]
        [JsonStringEnumMemberName(_typeBaseUri + "already-exists")]
        AlreadyExists,

        [EnumMember(Value = _typeBaseUri + "file-not-found")]
        [JsonStringEnumMemberName(_typeBaseUri + "file-not-found")]
        FileNotFound,

        [EnumMember(Value = _typeBaseUri + "user-already-member")]
        [JsonStringEnumMemberName(_typeBaseUri + "user-already-member")]
        UserAlreadyMember,

        [EnumMember(Value = _typeBaseUri + "version-placement-conflict")]
        [JsonStringEnumMemberName(_typeBaseUri + "version-placement-conflict")]
        VersionPlacementConflict,

        [EnumMember(Value = _typeBaseUri + "file-already-present")]
        [JsonStringEnumMemberName(_typeBaseUri + "file-already-present")]
        FileAlreadyPresent,

        [EnumMember(Value = _typeBaseUri + "file-awaiting-deletion")]
        [JsonStringEnumMemberName(_typeBaseUri + "file-awaiting-deletion")]
        FileAwaitingDeletion,

        [EnumMember(Value = _typeBaseUri + "file-busy")]
        [JsonStringEnumMemberName(_typeBaseUri + "file-busy")]
        FileBusy,

        [EnumMember(Value = _typeBaseUri + "upload-changed")]
        [JsonStringEnumMemberName(_typeBaseUri + "upload-changed")]
        UploadChanged,

        [EnumMember(Value = _typeBaseUri + "upload-invalid")]
        [JsonStringEnumMemberName(_typeBaseUri + "upload-invalid")]
        UploadInvalid,

        [EnumMember(Value = _typeBaseUri + "already-registered")]
        [JsonStringEnumMemberName(_typeBaseUri + "already-registered")]
        AlreadyRegistered,

        [EnumMember(Value = _typeBaseUri + "mod-in-use")]
        [JsonStringEnumMemberName(_typeBaseUri + "mod-in-use")]
        ModInUse,

        [EnumMember(Value = _typeBaseUri + "cannot-delete-only-mod-version")]
        [JsonStringEnumMemberName(_typeBaseUri + "cannot-delete-only-mod-version")]
        CannotDeleteOnlyModVersion,

        [EnumMember(Value = _typeBaseUri + "hash-mismatch")]
        [JsonStringEnumMemberName(_typeBaseUri + "hash-mismatch")]
        HashMismatch,

        [EnumMember(Value = _typeBaseUri + "invalid-hash")]
        [JsonStringEnumMemberName(_typeBaseUri + "invalid-hash")]
        InvalidHash,

        [EnumMember(Value = _typeBaseUri + "invalid-file-size")]
        [JsonStringEnumMemberName(_typeBaseUri + "invalid-file-size")]
        InvalidFileSize,

        [EnumMember(Value = _typeBaseUri + "invalid-image-set")]
        [JsonStringEnumMemberName(_typeBaseUri + "invalid-image-set")]
        InvalidImageSet,

        [EnumMember(Value = _typeBaseUri + "invalid-mod-attributes")]
        [JsonStringEnumMemberName(_typeBaseUri + "invalid-mod-attributes")]
        InvalidModAttributes,

        [EnumMember(Value = _typeBaseUri + "invalid-mod-dependencies")]
        [JsonStringEnumMemberName(_typeBaseUri + "invalid-mod-dependencies")]
        InvalidModDependencies,

        [EnumMember(Value = _typeBaseUri + "invalid-mod-metadata-revision")]
        [JsonStringEnumMemberName(_typeBaseUri + "invalid-mod-metadata-revision")]
        InvalidModMetadataRevision,

        [EnumMember(Value = _typeBaseUri + "cannot-delete-head-savegame-snapshot")]
        [JsonStringEnumMemberName(_typeBaseUri + "cannot-delete-head-savegame-snapshot")]
        CannotDeleteHeadSavegameSnapshot,

        [EnumMember(Value = _typeBaseUri + "not-archived")]
        [JsonStringEnumMemberName(_typeBaseUri + "not-archived")]
        NotArchived,

        [EnumMember(Value = _typeBaseUri + "batch-too-large")]
        [JsonStringEnumMemberName(_typeBaseUri + "batch-too-large")]
        BatchTooLarge,

        [EnumMember(Value = _typeBaseUri + "ignored-mod-pinned")]
        [JsonStringEnumMemberName(_typeBaseUri + "ignored-mod-pinned")]
        IgnoredModPinned,

        [EnumMember(Value = _typeBaseUri + "invalid-cursor")]
        [JsonStringEnumMemberName(_typeBaseUri + "invalid-cursor")]
        InvalidCursor,

        [EnumMember(Value = _typeBaseUri + "invite-not-found")]
        [JsonStringEnumMemberName(_typeBaseUri + "invite-not-found")]
        InviteNotFound,

        [EnumMember(Value = _typeBaseUri + "invite-not-usable")]
        [JsonStringEnumMemberName(_typeBaseUri + "invite-not-usable")]
        InviteNotUsable,

        [EnumMember(Value = _typeBaseUri + "invite-code-not-yours")]
        [JsonStringEnumMemberName(_typeBaseUri + "invite-code-not-yours")]
        InviteCodeNotYours,

        [EnumMember(Value = _typeBaseUri + "invite-redemption-conflict")]
        [JsonStringEnumMemberName(_typeBaseUri + "invite-redemption-conflict")]
        InviteRedemptionConflict,

        [EnumMember(Value = _typeBaseUri + "invite-changed")]
        [JsonStringEnumMemberName(_typeBaseUri + "invite-changed")]
        InviteChanged,

        [EnumMember(Value = _typeBaseUri + "invalid-invite-limits")]
        [JsonStringEnumMemberName(_typeBaseUri + "invalid-invite-limits")]
        InvalidInviteLimits,

        [EnumMember(Value = _typeBaseUri + "invite-cannot-grant-admin")]
        [JsonStringEnumMemberName(_typeBaseUri + "invite-cannot-grant-admin")]
        InviteCannotGrantAdmin,

        [EnumMember(Value = _typeBaseUri + "profile-revision-stale")]
        [JsonStringEnumMemberName(_typeBaseUri + "profile-revision-stale")]
        ProfileRevisionStale,

        [EnumMember(Value = _typeBaseUri + "savegame-snapshot-stale")]
        [JsonStringEnumMemberName(_typeBaseUri + "savegame-snapshot-stale")]
        SavegameSnapshotStale,

        [EnumMember(Value = _typeBaseUri + "savegame-check-in-unknown")]
        [JsonStringEnumMemberName(_typeBaseUri + "savegame-check-in-unknown")]
        SavegameCheckInUnknown,

        [EnumMember(Value = _typeBaseUri + "savegame-checkout-conflict")]
        [JsonStringEnumMemberName(_typeBaseUri + "savegame-checkout-conflict")]
        SavegameCheckoutConflict,

        [EnumMember(Value = _typeBaseUri + "savegame-head-moved")]
        [JsonStringEnumMemberName(_typeBaseUri + "savegame-head-moved")]
        SavegameHeadMoved,

        [EnumMember(Value = _typeBaseUri + "savegame-claim-changed")]
        [JsonStringEnumMemberName(_typeBaseUri + "savegame-claim-changed")]
        SavegameClaimChanged,

        [EnumMember(Value = _typeBaseUri + "savegame-not-checked-out")]
        [JsonStringEnumMemberName(_typeBaseUri + "savegame-not-checked-out")]
        SavegameNotCheckedOut,

        [EnumMember(Value = _typeBaseUri + "savegame-claim-held-by-other")]
        [JsonStringEnumMemberName(_typeBaseUri + "savegame-claim-held-by-other")]
        SavegameClaimHeldByOther,

        [EnumMember(Value = _typeBaseUri + "profile-in-use-by-savegame")]
        [JsonStringEnumMemberName(_typeBaseUri + "profile-in-use-by-savegame")]
        ProfileInUseBySavegame,

        [EnumMember(Value = _typeBaseUri + "invalid-mod-file-name")]
        [JsonStringEnumMemberName(_typeBaseUri + "invalid-mod-file-name")]
        InvalidModFileName,

        [EnumMember(Value = _typeBaseUri + "savegame-profile-not-paired")]
        [JsonStringEnumMemberName(_typeBaseUri + "savegame-profile-not-paired")]
        SavegameProfileNotPaired,

        [EnumMember(Value = _typeBaseUri + "unknown-modhub-game")]
        [JsonStringEnumMemberName(_typeBaseUri + "unknown-modhub-game")]
        UnknownModHubGame,

        [EnumMember(Value = _typeBaseUri + "trust-code-not-found")]
        [JsonStringEnumMemberName(_typeBaseUri + "trust-code-not-found")]
        TrustCodeNotFound,

        [EnumMember(Value = _typeBaseUri + "trust-code-not-usable")]
        [JsonStringEnumMemberName(_typeBaseUri + "trust-code-not-usable")]
        TrustCodeNotUsable,

        [EnumMember(Value = _typeBaseUri + "trust-code-redemption-conflict")]
        [JsonStringEnumMemberName(_typeBaseUri + "trust-code-redemption-conflict")]
        TrustCodeRedemptionConflict,

        [EnumMember(Value = _typeBaseUri + "invalid-display-name")]
        [JsonStringEnumMemberName(_typeBaseUri + "invalid-display-name")]
        InvalidDisplayName,

        [EnumMember(Value = _typeBaseUri + "client-build-mismatch")]
        [JsonStringEnumMemberName(_typeBaseUri + "client-build-mismatch")]
        ClientBuildMismatch,

        [EnumMember(Value = _typeBaseUri + "user-blocked")]
        [JsonStringEnumMemberName(_typeBaseUri + "user-blocked")]
        UserBlocked,

        [EnumMember(Value = _typeBaseUri + "repo-changed")]
        [JsonStringEnumMemberName(_typeBaseUri + "repo-changed")]
        RepoChanged,

        [EnumMember(Value = _typeBaseUri + "profile-changed")]
        [JsonStringEnumMemberName(_typeBaseUri + "profile-changed")]
        ProfileChanged,

        [EnumMember(Value = _typeBaseUri + "savegame-changed")]
        [JsonStringEnumMemberName(_typeBaseUri + "savegame-changed")]
        SavegameChanged,

        [EnumMember(Value = _typeBaseUri + "invalid-mod-id")]
        [JsonStringEnumMemberName(_typeBaseUri + "invalid-mod-id")]
        InvalidModId,

        [EnumMember(Value = _typeBaseUri + "invalid-mod-version-id")]
        [JsonStringEnumMemberName(_typeBaseUri + "invalid-mod-version-id")]
        InvalidModVersionId,

        [EnumMember(Value = _typeBaseUri + "invalid-image-format")]
        [JsonStringEnumMemberName(_typeBaseUri + "invalid-image-format")]
        InvalidImageFormat,

        [EnumMember(Value = _typeBaseUri + "invalid-name")]
        [JsonStringEnumMemberName(_typeBaseUri + "invalid-name")]
        InvalidName,

        [EnumMember(Value = _typeBaseUri + "invalid-label")]
        [JsonStringEnumMemberName(_typeBaseUri + "invalid-label")]
        InvalidLabel,

        [EnumMember(Value = _typeBaseUri + "invalid-game-key")]
        [JsonStringEnumMemberName(_typeBaseUri + "invalid-game-key")]
        InvalidGameKey,

        [EnumMember(Value = _typeBaseUri + "unknown-adapter")]
        [JsonStringEnumMemberName(_typeBaseUri + "unknown-adapter")]
        UnknownAdapter,

        [EnumMember(Value = _typeBaseUri + "invalid-request")]
        [JsonStringEnumMemberName(_typeBaseUri + "invalid-request")]
        InvalidRequest,

        [EnumMember(Value = _typeBaseUri + "unexpected")]
        [JsonStringEnumMemberName(_typeBaseUri + "unexpected")]
        Unexpected,
    }
}
