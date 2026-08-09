using ClickDoc.Core.Geometry;
using ClickDoc.Core.Models;

namespace ClickDoc.Tests;

public class CropCalculatorTests
{
    private static readonly RectI Image1920x1080 = new(0, 0, 1920, 1080);

    [Fact]
    public void Calculate_EmptyImageBounds_ReturnsEmpty()
    {
        CropCalculator.Calculate(RectI.Empty, PointI.Empty, RectI.Empty, RectI.Empty)
            .Should().Be(RectI.Empty);
    }

    [Fact]
    public void Calculate_NormalElement_ExpandsByPaddingAndClampsToMinimum()
    {
        var element = new RectI(100, 100, 200, 100);
        var result = CropCalculator.Calculate(element, new PointI(200, 150), RectI.Empty, Image1920x1080);

        result.Should().Be(new RectI(0, 0, 640, 360));
    }

    [Fact]
    public void Calculate_NoElement_UsesClickCenterFallbackSize()
    {
        var click = new PointI(960, 540); // 1920x1080 中心
        var result = CropCalculator.Calculate(RectI.Empty, click, RectI.Empty, Image1920x1080);

        result.Should().Be(new RectI(560, 315, 800, 450));
    }

    [Fact]
    public void Calculate_HugeElement_DegradesToWindowAndKeepsAspect()
    {
        var window = new RectI(0, 0, 1000, 800);
        var bigElement = new RectI(0, 0, 800, 700); // 占窗口 70%
        var result = CropCalculator.Calculate(bigElement, new PointI(400, 350), window, Image1920x1080);

        result.Should().Be(new RectI(0, 22, 1344, 756));
    }

    [Theory]
    [InlineData(1600, 400, 1600, 900)] // 太宽 → 增高到 16:9
    public void ApplyAspectRatio_16By9_WideInput_GrowsHeight(int w, int h, int ew, int eh)
    {
        var (rw, rh) = CropCalculator.ApplyAspectRatio(w, h, CropAspectRatio.Ratio16By9, new RectI(0, 0, 5000, 5000));
        rw.Should().Be(ew);
        rh.Should().Be(eh);
    }

    [Fact]
    public void ApplyAspectRatio_4By3_WideInput_GrowsHeight()
    {
        var (rw, rh) = CropCalculator.ApplyAspectRatio(1200, 300, CropAspectRatio.Ratio4By3, new RectI(0, 0, 5000, 5000));
        rw.Should().Be(1200);
        rh.Should().Be(900);
    }

    [Fact]
    public void ApplyAspectRatio_Free_ReturnsUnchanged()
    {
        var (rw, rh) = CropCalculator.ApplyAspectRatio(1200, 300, CropAspectRatio.Free, new RectI(0, 0, 5000, 5000));
        rw.Should().Be(1200);
        rh.Should().Be(300);
    }

    [Fact]
    public void RecalculateForStep_MatchesCalculateForSameInputs()
    {
        var step = new Step
        {
            Screenshot = new ScreenshotRef { FullWidth = 1920, FullHeight = 1080 },
            Target = new StepTarget { BoundingRect = new RectI(100, 100, 200, 100) },
        };

        var result = CropCalculator.RecalculateForStep(step);
        var expected = CropCalculator.Calculate(
            new RectI(100, 100, 200, 100), new PointI(200, 150), RectI.Empty, Image1920x1080);

        result.Should().Be(expected);
    }
}
