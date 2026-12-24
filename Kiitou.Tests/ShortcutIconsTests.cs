using Kiitou.Services;

namespace Kiitou.Tests;

public class ShortcutIconsTests
{
    private static Stream FakeIcon(string color) => new MemoryStream(System.Text.Encoding.UTF8.GetBytes("icon " + color));

    [Fact]
    public void EveryColorGetsAnIconFileAndUnchangedFilesAreLeftAlone()
    {
        using var dir = new TempDirectory();
        var icons = new ShortcutIcons(dir.File("Kiitou.exe"), dir.File("icons"), []);
        icons.EnsureIconFiles(FakeIcon);

        foreach (string color in ThemeCatalog.Colors)
            Assert.Equal("icon " + color, File.ReadAllText(icons.IconPath(color)));

        DateTime written = File.GetLastWriteTimeUtc(icons.IconPath("teal"));
        Thread.Sleep(50);
        icons.EnsureIconFiles(FakeIcon);
        Assert.Equal(written, File.GetLastWriteTimeUtc(icons.IconPath("teal")));
    }

    [Fact]
    public void OnlyShortcutsToThisKiitouGetTheColoredIcon()
    {
        using var dir = new TempDirectory();
        string exe = dir.File("Kiitou.exe");
        File.WriteAllText(exe, "");
        string other = dir.File("Other.exe");
        File.WriteAllText(other, "");
        string links = Directory.CreateDirectory(dir.File("links")).FullName;
        string mine = Path.Combine(links, "Kiitou.lnk");
        string theirs = Path.Combine(links, "Other.lnk");
        ShortcutIcons.Create(mine, exe);
        ShortcutIcons.Create(theirs, other);

        var icons = new ShortcutIcons(exe, dir.File("icons"), [links, dir.File("missing-folder")]);
        icons.EnsureIconFiles(FakeIcon);

        IReadOnlyList<string> changed = icons.Apply("teal");
        Assert.Equal([mine], changed);
        var read = ShortcutIcons.Read(mine);
        Assert.NotNull(read);
        Assert.Equal(icons.IconPath("teal"), read.Value.IconFile, ignoreCase: true);
        Assert.Equal(exe, read.Value.Target, ignoreCase: true);
        Assert.Equal("", ShortcutIcons.Read(theirs)!.Value.IconFile);

        // Same color again changes nothing; another color changes it back.
        Assert.Empty(icons.Apply("teal"));
        Assert.Equal([mine], icons.Apply("gold"));
        Assert.Equal(icons.IconPath("gold"), ShortcutIcons.Read(mine)!.Value.IconFile, ignoreCase: true);
    }

    [Fact]
    public void WithoutIconFilesNothingIsChanged()
    {
        using var dir = new TempDirectory();
        string exe = dir.File("Kiitou.exe");
        File.WriteAllText(exe, "");
        string links = Directory.CreateDirectory(dir.File("links")).FullName;
        ShortcutIcons.Create(Path.Combine(links, "Kiitou.lnk"), exe);
        Assert.Empty(new ShortcutIcons(exe, dir.File("icons"), [links]).Apply("teal"));
    }
}
