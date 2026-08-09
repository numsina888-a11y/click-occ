using System.IO;
using System.Threading;
using ClickDoc.Core.Models;
using ClickDoc.Core.Storage;

namespace ClickDoc.Tests;

public class GuideAndRepositoryTests
{
    [Fact]
    public void Guide_Reindex_AssignsSequentialIndices()
    {
        var g = new Guide();
        g.AddStep(new Step { Type = StepType.Click, GeneratedText = "第一步" });
        g.AddStep(new Step { Type = StepType.Click, GeneratedText = "第二步" });

        g.Steps[0].Index.Should().Be(1);
        g.Steps[1].Index.Should().Be(2);
    }

    [Fact]
    public void Guide_MoveStep_ReordersAndReindexes()
    {
        var g = new Guide();
        g.AddStep(new Step { GeneratedText = "A" });
        g.AddStep(new Step { GeneratedText = "B" });
        var id = g.Steps[0].Id;

        g.MoveStep(id, 1);

        g.Steps[1].Id.Should().Be(id);
        g.Steps[0].Index.Should().Be(1);
        g.Steps[1].Index.Should().Be(2);
    }

    [Fact]
    public void Guide_RemoveStep_DecrementsAndReindexes()
    {
        var g = new Guide();
        g.AddStep(new Step { GeneratedText = "A" });
        g.AddStep(new Step { GeneratedText = "B" });
        var id = g.Steps[1].Id;

        g.RemoveStep(id).Should().BeTrue();
        g.Steps.Should().HaveCount(1);
        g.Steps[0].Index.Should().Be(1);
    }

    [Fact]
    public void Guide_FindPlaceholderIndices_ReturnsUnfilledSteps()
    {
        var g = new Guide();
        g.AddStep(new Step { GeneratedText = "" });
        g.AddStep(new Step { GeneratedText = "done" });
        g.AddStep(new Step { GeneratedText = "x [请填写]" });

        g.FindPlaceholderIndices().Should().BeEquivalentTo(new[] { 1, 3 });
    }

    [Fact]
    public void Guide_CoverStep_ReturnsFirstStepWithScreenshot()
    {
        var g = new Guide();
        var s1 = new Step { Screenshot = new ScreenshotRef { Raw = "a.png", FullWidth = 100, FullHeight = 100 } };
        var s2 = new Step { Screenshot = new ScreenshotRef { Raw = "b.png", FullWidth = 100, FullHeight = 100 } };
        g.AddStep(s1);
        g.AddStep(s2);

        var cover = g.CoverStep();
        cover.Should().NotBeNull();
        cover!.Id.Should().Be(s1.Id);
    }

    [Fact]
    public async Task Repository_CreateThenLoad_RoundTripsGuide()
    {
        var root = Path.Combine(Path.GetTempPath(), "clickdoc-repo-" + Guid.NewGuid().ToString("N"));
        try
        {
            var repo = new FileSystemGuideRepository(root);
            var created = await repo.CreateAsync("测试指南", new GuideContext { PrimaryApp = "App" }, CancellationToken.None);

            created.Id.Should().NotBe(Guid.Empty);
            GuidePaths.IsGuideDirectory(repo.GetGuideDirectory(created)).Should().BeTrue();

            var loaded = await repo.LoadAsync(repo.GetGuideDirectory(created), CancellationToken.None);
            loaded.Title.Should().Be("测试指南");
            loaded.Context.PrimaryApp.Should().Be("App");

            created.AddStep(new Step { GeneratedText = "第一步" });
            await repo.SaveAsync(created, CancellationToken.None);

            var reloaded = await repo.LoadAsync(repo.GetGuideDirectory(created), CancellationToken.None);
            reloaded.Steps.Should().HaveCount(1);
            reloaded.Steps[0].GeneratedText.Should().Be("第一步");
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }
}
