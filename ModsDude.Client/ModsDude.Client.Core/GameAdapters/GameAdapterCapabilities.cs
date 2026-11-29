namespace ModsDude.Client.Core.GameAdapters;

public static class GameAdapterCapabilities
{
    extension(IBaseGameAdapter adapter)
    {
        /// <summary>Whether a repo of this game has profiles. A profile is a mod list, so only a game with mods has them.</summary>
        public bool HasProfiles => adapter.CanSupportMods;
    }
}
