using ClickDoc.Core.Models;
using ClickDoc.Core.Text;

namespace ClickDoc.Tests;

public class DescriptionGeneratorTests
{
    private readonly DescriptionGenerator _gen = new();

    [Fact]
    public void Verb_CheckBoxClick_Becomes勾选()
    {
        DescriptionGenerator.Verb(StepType.Click, new StepTarget { ControlType = "CheckBox" }).Should().Be("勾选");
    }

    [Fact]
    public void Verb_DoubleClick_Is双击()
    {
        DescriptionGenerator.Verb(StepType.DoubleClick, new StepTarget()).Should().Be("双击");
    }

    [Fact]
    public void ControlTypeText_ListItem_ReturnsEmpty()
    {
        DescriptionGenerator.ControlTypeText(new StepTarget { ControlType = "ListItem" }).Should().BeEmpty();
    }

    [Fact]
    public void ControlTypeText_Button_Localizes()
    {
        DescriptionGenerator.ControlTypeText(new StepTarget { ControlType = "Button" }).Should().Be("按钮");
    }

    [Fact]
    public void Orientation_TopLeftPoint_Returns左上角()
    {
        var target = new StepTarget { WindowRect = new RectI(0, 0, 100, 100) };
        DescriptionGenerator.Orientation(new PointI(10, 10), target).Should().Be("左上角");
    }

    [Fact]
    public void Generate_PasswordField_NeverLeaksPlaintext()
    {
        var action = new CapturedAction { Type = StepType.Type, Point = new PointI(1, 1) };
        var target = new StepTarget { IsPassword = true, Name = "密码", ControlType = "Edit" };

        var text = _gen.Generate(action, target, new DescriptionTemplate());

        text.Should().Be("在密码框中输入密码 🔒");
    }

    [Fact]
    public void Generate_WindowSwitch_UsesWindowTitle()
    {
        var action = new CapturedAction { Type = StepType.WindowSwitch };
        var target = new StepTarget { WindowTitle = "记事本" };

        var text = _gen.Generate(action, target, new DescriptionTemplate());

        text.Should().Be("切换到『记事本』窗口");
    }

    [Fact]
    public void Generate_UnnamedManualTarget_FallsBackToPlaceholder()
    {
        var action = new CapturedAction { Type = StepType.Click };
        var target = new StepTarget { ResolvedBy = ResolvedBy.Manual };

        var text = _gen.Generate(action, target, new DescriptionTemplate());

        text.Should().Contain("[请填写]");
    }
}
