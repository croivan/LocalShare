using LocalShare.Core;

namespace LocalShare.Tests;

public class NamesTests
{
    [Theory]
    [InlineData("../tajna.txt")]
    [InlineData("a/../../b")]
    [InlineData("/apsolutno")]
    [InlineData("a//b")]
    [InlineData("a/./b")]
    [InlineData("")]
    [InlineData(null)]
    public void OdbijaPutanjeKojeIzlazeIzMape(string? path) => Assert.Null(Names.SafeSegments(path));

    [Theory]
    [InlineData("C:\\Windows\\a.txt", "C__Windows_a.txt")]
    [InlineData("..\\..\\a.txt", ".._.._a.txt")]
    [InlineData("a.txt:skriveno", "a.txt_skriveno")]
    [InlineData("CON", "_CON")]
    [InlineData("nul.txt", "_nul.txt")]
    [InlineData("com1 .txt", "_com1 .txt")]
    [InlineData("kraj. . ", "kraj")]
    [InlineData("...", "_")]
    [InlineData("slika\u202Egpj.exe", "slika_gpj.exe")]
    [InlineData("Šuma đ ž.jpg", "Šuma đ ž.jpg")]
    [InlineData("c\u030Cas\u030C.txt", "čaš.txt")]
    public void CistiImena(string input, string expected) => Assert.Equal([expected], Names.SafeSegments(input)!);

    [Fact]
    public void NeispravanUnicodeNeRušiPrimanje() => Assert.Equal(["_"], Names.SafeSegments((char)0xD800 + ".txt")!);

    [Fact]
    public void SkracujePredugaImenaIČuvaNastavak()
    {
        var name = Names.SafeSegments(new string('a', 300) + ".jpg")![0];
        Assert.Equal(200, name.Length);
        Assert.EndsWith(".jpg", name);
    }

    [Theory]
    [InlineData("slika.jpg", false, "slika (2).jpg")]
    [InlineData("v1.2", true, "v1.2 (2)")]
    [InlineData(".gitignore", false, ".gitignore (2)")]
    [InlineData("bez", false, "bez (2)")]
    public void DodajeBroj(string name, bool folder, string expected) => Assert.Equal(expected, Names.Numbered(name, 2, folder));

    [Fact]
    public void ImeUredajaBezKontrolnihZnakova()
    {
        Assert.Equal("Ured", Names.Clean("U\nr\u202Eed\0", "x"));
        Assert.Equal("x", Names.Clean("  \t", "x"));
        Assert.True(Names.Clean(new string('ž', 100), "x").Length <= 40);
    }
}

public class FirewallTests
{
    private const string Exe = @"C:\Alati\LocalShare.exe";
    private static string Rule(string action, string extra) => $"v2.33|Action={action}|Active=TRUE|Dir=In|App=c:\\alati\\localshare.exe|{extra}Name=x|";

    [Fact]
    public void PrepoznajeStanja()
    {
        Assert.Equal(FirewallState.NoRule, WindowsFirewall.Evaluate([], Exe, ["Public"]));
        Assert.Equal(FirewallState.Ok, WindowsFirewall.Evaluate([Rule("Allow", "RA4=LocalSubnet|")], Exe, ["Public"]));
        Assert.Equal(FirewallState.NoRule, WindowsFirewall.Evaluate([Rule("Allow", "Profile=Private|")], Exe, ["Public"]));
        Assert.Equal(FirewallState.NoRule, WindowsFirewall.Evaluate([Rule("Allow", "Protocol=6|")], Exe, ["Public"]));
        Assert.Equal(FirewallState.Ok, WindowsFirewall.Evaluate([Rule("Allow", "Protocol=6|"), Rule("Allow", "Protocol=17|")], Exe, ["Public"]));
        Assert.Equal(FirewallState.Blocked, WindowsFirewall.Evaluate([Rule("Allow", ""), Rule("Block", "Protocol=6|Profile=Public|")], Exe, ["Public"]));
        Assert.Equal(FirewallState.NoRule, WindowsFirewall.Evaluate([Rule("Allow", "")], @"D:\Drugo.exe", ["Public"]));
    }
}
