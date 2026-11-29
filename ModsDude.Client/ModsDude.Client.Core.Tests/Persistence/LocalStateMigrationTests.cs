using Microsoft.Extensions.Logging.Abstractions;
using ModsDude.Client.Core.GameAdapters;
using ModsDude.Client.Core.Models;
using ModsDude.Client.Core.Persistence;
using ModsDude.Client.Core.Tests.Sync;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ModsDude.Client.Core.Tests.Persistence;

public class LocalStateMigrationTests : IDisposable
{
    private const string _file = "state.json";

    private static readonly GameIdentity _fs25 = new("farmingSimulator", "fs25");

    private readonly TempDirectory _directory = new("local-state");


    [Fact]
    public void A_version_7_file_reads_its_times_as_utc()
    {
        WriteVersion7(
            seen: new()
            {
                ["never"] = "0001-01-01T00:00:00",
                ["stamped"] = "2026-10-06T19:09:12.029143Z",
                ["offsetless"] = "2026-10-06T19:09:12"
            },
            writtenAt: ["2026-11-13T22:42:31.8804542Z", "2026-11-13T22:42:31"]);

        var state = Read();

        Assert.Equal(LocalState.CurrentVersion, state.Version);
        Assert.Equal(DateTimeOffset.MinValue, state.FriendActivitySeenUntil["never"]);
        Assert.Equal(new DateTimeOffset(2026, 10, 6, 19, 9, 12, TimeSpan.Zero).AddTicks(291430), state.FriendActivitySeenUntil["stamped"]);
        Assert.Equal(new DateTimeOffset(2026, 10, 6, 19, 9, 12, TimeSpan.Zero), state.FriendActivitySeenUntil["offsetless"]);
        Assert.All(state.FriendActivitySeenUntil.Values, x => Assert.Equal(TimeSpan.Zero, x.Offset));

        var written = new DateTimeOffset(2026, 11, 13, 22, 42, 31, TimeSpan.Zero);
        Assert.Equal(
            [written.AddTicks(8804542), written],
            state.Games[_fs25].SavegameCheckouts.Select(x => x.WrittenAt));
    }

    [Fact]
    public void A_version_7_file_is_carried_forward_and_reads_the_same_again()
    {
        WriteVersion7(seen: new() { ["never"] = "0001-01-01T00:00:00" }, writtenAt: ["2026-11-13T22:42:31"]);

        var first = Read();
        var again = Read();

        Assert.Equal(first.FriendActivitySeenUntil, again.FriendActivitySeenUntil);
        Assert.Equal(
            first.Games[_fs25].SavegameCheckouts.Select(x => x.WrittenAt),
            again.Games[_fs25].SavegameCheckouts.Select(x => x.WrittenAt));
        Assert.Equal(LocalState.CurrentVersion, JsonNode.Parse(File.ReadAllText(_directory.Combine(_file)))!["Version"]!.GetValue<int>());
    }

    [Fact]
    public void A_version_7_file_without_times_reads_as_it_is()
    {
        File.WriteAllText(_directory.Combine(_file), """{ "Version": 7 }""");

        var state = Read();

        Assert.Empty(state.FriendActivitySeenUntil);
        Assert.Empty(state.Games);
    }

    public void Dispose() => _directory.Dispose();


    private LocalState Read()
        => new Store<LocalState>(_directory.Path, _file, LocalState.Schema, NullLogger.Instance).Read(x => x);

    private void WriteVersion7(Dictionary<string, string> seen, IReadOnlyList<string> writtenAt)
    {
        var game = new PersistedGame
        {
            GameAdapterId = new GameAdapterId("farmingSimulator", 1),
            Name = "Farming Simulator 25",
            AdapterLocalSettings = "{}"
        };

        for (var index = 0; index < writtenAt.Count; index++)
        {
            game.SavegameCheckouts.Add(new SavegameCheckoutBinding(
                Guid.NewGuid(),
                Guid.NewGuid(),
                new SavegameSlotRef(new TargetKey("client"), new SavegameSlotId($"savegame{index + 1}")),
                1,
                "aaaa",
                DateTimeOffset.UnixEpoch));
        }

        var state = new LocalState();
        state.Games[_fs25] = game;

        var document = JsonSerializer.SerializeToNode(state)!.AsObject();
        document["Version"] = 7;
        document["FriendActivitySeenUntil"] = new JsonObject(seen.Select(x => KeyValuePair.Create(x.Key, (JsonNode?)x.Value)));

        var checkouts = document["Games"]!["farmingSimulator#fs25"]!["SavegameCheckouts"]!.AsArray();
        for (var i = 0; i < writtenAt.Count; i++)
        {
            checkouts[i]!["WrittenAt"] = writtenAt[i];
        }

        File.WriteAllText(_directory.Combine(_file), document.ToJsonString());
    }
}
