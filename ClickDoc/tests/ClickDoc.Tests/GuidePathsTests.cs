using System.IO;
using ClickDoc.Core.Models;
using ClickDoc.Core.Storage;

namespace ClickDoc.Tests;

public class GuidePathsTests
{
    [Fact]
    public void SanitizeTitle_EmptyOrWhitespace_FallsBackToDefault()
    {
        GuidePaths.SanitizeTitle(null).Should().Be("未命名指南");
        GuidePaths.SanitizeTitle("   ").Should().Be("未命名指南");
        GuidePaths.SanitizeTitle("").Should().Be("未命名指南");
    }

    [Fact]
    public void SanitizeTitle_RemovesInvalidCharacters()
    {
        GuidePaths.SanitizeTitle("a/b:c*?").Should().Be("abc");
        GuidePaths.SanitizeTitle("ok\tname").Should().Be("okname");
    }

    [Fact]
    public void SanitizeTitle_TruncatesToMaxLength()
    {
        var longTitle = new string('x', 100);
        GuidePaths.SanitizeTitle(longTitle).Length.Should().Be(60);
    }

    [Fact]
    public void SanitizeTitle_TrimsTrailingDotsAndSpaces()
    {
        GuidePaths.SanitizeTitle("hello. ").Should().Be("hello");
    }

    [Fact]
    public void BuildDirectoryName_PrefixesDate()
    {
        var created = new DateTimeOffset(2024, 1, 5, 0, 0, 0, TimeSpan.Zero);
        GuidePaths.BuildDirectoryName("我的指南", created).Should().Be("20240105-我的指南");
    }

    [Fact]
    public void RawRelative_And_RenderedRelative_UseForwardSlash()
    {
        GuidePaths.RawRelative(1, "full").Should().Be("assets/raw/001-full.png");
        GuidePaths.RawRelative(12, "pre").Should().Be("assets/raw/012-pre.png");
        GuidePaths.RenderedRelative(3).Should().Be("assets/rendered/003.png");
    }

    [Fact]
    public void ToAbsolute_ConvertsForwardSlashRelativeToFullPath()
    {
        var dir = @"D:\tmp\guide";
        var abs = GuidePaths.ToAbsolute(dir, "assets/raw/001-full.png");
        abs.Should().Be(Path.GetFullPath(Path.Combine(dir, "assets/raw/001-full.png")));
    }

    [Fact]
    public void ToRelative_RoundTripsWithToAbsolute()
    {
        var dir = @"D:\tmp\guide";
        var abs = Path.GetFullPath(Path.Combine(dir, "assets/raw/001-full.png"));
        var rel = GuidePaths.ToRelative(dir, abs);
        rel.Should().Be("assets/raw/001-full.png");
    }

    [Fact]
    public void IsGuideDirectory_RequiresGuideJson()
    {
        var tmp = Path.Combine(Path.GetTempPath(), "clickdoc-gp-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(tmp);
            GuidePaths.IsGuideDirectory(tmp).Should().BeFalse();

            File.WriteAllText(GuidePaths.GuideFile(tmp), "{}");
            GuidePaths.IsGuideDirectory(tmp).Should().BeTrue();
        }
        finally
        {
            if (Directory.Exists(tmp)) Directory.Delete(tmp, true);
        }
    }
}
