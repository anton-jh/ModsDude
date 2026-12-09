using ModsDude.Client.Core.GameAdapters.Implementations.FarmingSimulatorV1;
using ModsDude.Client.Core.Models;
using System.IO.Compression;
using System.Text;

namespace ModsDude.Client.Core.Tests.GameAdapters;

/// <summary>The mods a Farming Simulator archive declares it needs, read from a real archive.</summary>
public class FarmingSimulatorModDependenciesTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("modsdude-dependency-tests").FullName;


    public void Dispose()
    {
        GC.SuppressFinalize(this);
        Directory.Delete(_folder, true);
    }


    [Fact]
    public async Task Declared_dependencies_are_normalized_and_sorted()
    {
        WriteMod("FS25_Trailer", "<dependencies><dependency>FS25_Zeta</dependency><dependency> FS25_Alpha </dependency></dependencies>");

        var mod = await ScanOne();

        Assert.Equal([ModKey.From("fs25_alpha"), ModKey.From("fs25_zeta")], mod.Dependencies);
    }

    [Fact]
    public async Task A_mod_without_dependencies_declares_none()
    {
        WriteMod("FS25_Trailer", "");

        Assert.Empty((await ScanOne()).Dependencies);
    }

    [Fact]
    public async Task Paid_dlcs_repeats_the_mod_itself_and_names_that_cannot_be_ids_are_left_out()
    {
        WriteMod("FS25_Trailer",
            """
            <dependencies>
                <dependency>pdlc_forestryPack</dependency>
                <dependency>FS25_Base</dependency>
                <dependency>fs25_base</dependency>
                <dependency>FS25_Trailer</dependency>
                <dependency>bad/name</dependency>
                <dependency></dependency>
            </dependencies>
            """);

        Assert.Equal([ModKey.From("fs25_base")], (await ScanOne()).Dependencies);
    }


    private async Task<LocalMod> ScanOne()
        => Assert.Single(await new FarmingSimulatorBaseModAdapter(FarmingSimulatorGameVersion.Fs25).GetModsFromFolder(_folder, CancellationToken.None));

    private void WriteMod(string id, string descBody)
    {
        var modDesc = $"""
            <?xml version="1.0" encoding="utf-8" standalone="no"?>
            <modDesc descVersion="95">
                <author>Someone</author>
                <version>1.0.0.0</version>
                <title><en>{id}</en></title>
                <description><en>A mod.</en></description>
                {descBody}
            </modDesc>
            """;

        using var file = File.Create(Path.Combine(_folder, $"{id}.zip"));
        using var archive = new ZipArchive(file, ZipArchiveMode.Create);
        using var entry = archive.CreateEntry("modDesc.xml").Open();

        entry.Write(Encoding.UTF8.GetBytes(modDesc));
    }
}
