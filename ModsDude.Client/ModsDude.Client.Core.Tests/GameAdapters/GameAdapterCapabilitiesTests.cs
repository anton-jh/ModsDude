using ModsDude.Client.Core.GameAdapters;
using ModsDude.Client.Core.GameAdapters.DynamicForms;

namespace ModsDude.Client.Core.Tests.GameAdapters;

public class GameAdapterCapabilitiesTests
{
    [Fact]
    public void A_game_with_mods_has_profiles()
    {
        IBaseGameAdapter adapter = new FakeMultiTargetBaseGameAdapter();

        Assert.True(adapter.HasProfiles);
    }

    [Fact]
    public void A_game_without_mods_has_no_profiles()
    {
        IBaseGameAdapter adapter = new SavegameOnlyGameAdapter();

        Assert.False(adapter.HasProfiles);
    }


    /// <summary>The fake, as a game that only has savegames.</summary>
    private sealed class SavegameOnlyGameAdapter : FakeMultiTargetGameAdapter, IBaseGameAdapter
    {
        private readonly IBaseGameAdapter _inner = new FakeMultiTargetBaseGameAdapter();

        public DynamicForm BaseSettings => _inner.BaseSettings;
        public bool CanSupportMods => false;
        public bool CanSupportSavegames => true;
        public IReadOnlyList<string> ProcessNames => _inner.ProcessNames;

        public DynamicForm GetLocalSettingsTemplate() => _inner.GetLocalSettingsTemplate();
        public DynamicForm DeserializeLocalSettings(string serializedLocalSettings) => _inner.DeserializeLocalSettings(serializedLocalSettings);
        public Func<T>? GetBaseCapabilityAdapterFactory<T>() => _inner.GetBaseCapabilityAdapterFactory<T>();
        public ILocalGameAdapter WithLocalSettings(string serializedLocalSettings) => _inner.WithLocalSettings(serializedLocalSettings);
        public ILocalGameAdapter WithLocalSettings(DynamicForm localSettings) => _inner.WithLocalSettings(localSettings);
    }
}
