using LocalShare.App;

namespace LocalShare.Tests;

/// <summary>Prelazak sa starog programa (Slanje) ne smije izgubiti uparena računala.</summary>
public sealed class PredecessorTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "localshare-prelazak-" + Guid.NewGuid().ToString("N"));
    private string New => Path.Combine(_dir, "LocalShare", "glavni");
    private string Old => Path.Combine(_dir, "Slanje", "glavni");

    public PredecessorTests()
    {
        Directory.CreateDirectory(Path.Combine(Old, "sinkronizacija"));
        File.WriteAllText(Path.Combine(Old, "identitet.bin"), "stari");
        File.WriteAllText(Path.Combine(Old, "radi.lock"), "");
        File.WriteAllText(Path.Combine(Old, "sinkronizacija", "a.json"), "{}");
        Directory.CreateDirectory(New); // program je već napravio svoju praznu mapu
    }

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Fact]
    public void PreuzimaStarePodatkeSamoJednom()
    {
        Assert.True(Predecessor.TakeOver(New, Old));
        Assert.Equal("stari", File.ReadAllText(Path.Combine(New, "identitet.bin")));
        Assert.True(File.Exists(Path.Combine(New, "sinkronizacija", "a.json")));
        Assert.False(Directory.Exists(Old));

        // Netko ponovno pokrene stari program: naši podaci ostaju.
        Directory.CreateDirectory(Old);
        File.WriteAllText(Path.Combine(Old, "identitet.bin"), "drugi");
        Assert.True(Predecessor.TakeOver(New, Old));
        Assert.Equal("stari", File.ReadAllText(Path.Combine(New, "identitet.bin")));
    }

    [Fact]
    public void BezStarogProgramaNeRadiNišta()
    {
        Directory.Delete(Path.Combine(_dir, "Slanje"), recursive: true);
        Assert.True(Predecessor.TakeOver(New, Old));
        Assert.Empty(Directory.GetFileSystemEntries(New));
    }
}
