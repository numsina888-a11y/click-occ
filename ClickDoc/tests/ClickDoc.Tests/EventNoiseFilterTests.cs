using ClickDoc.Core.Models;
using ClickDoc.Core.Pipeline;

namespace ClickDoc.Tests;

public class EventNoiseFilterTests
{
    [Fact]
    public void TryAccept_DoubleClickWithinWindow_MergesToDoubleClick()
    {
        var f = new EventNoiseFilter();
        RawInputEvent Down(int t) => new(InputEventKind.MouseLeftDown, 100, 100, t);
        RawInputEvent Up(int t) => new(InputEventKind.MouseLeftUp, 100, 100, t);

        f.TryAccept(Down(1000), out _);
        f.TryAccept(Up(1050), out _);   // 第一次单击：挂起
        f.TryAccept(Down(1200), out _);
        bool ok = f.TryAccept(Up(1250), out var action); // 400ms 内同位置 → 双击

        ok.Should().BeTrue();
        action.Should().NotBeNull();
        action!.Type.Should().Be(StepType.DoubleClick);
        action.MergedCount.Should().Be(2);
    }

    [Fact]
    public void TryAccept_TwoWheelsWithinWindow_MergeOnTick()
    {
        var f = new EventNoiseFilter();
        f.TryAccept(new RawInputEvent(InputEventKind.MouseWheel, 10, 10, 1000, wheelDelta: 100), out _);
        f.TryAccept(new RawInputEvent(InputEventKind.MouseWheel, 10, 10, 1500, wheelDelta: -50), out _);

        var scroll = f.Tick(2501);

        scroll.Should().NotBeNull();
        scroll!.Type.Should().Be(StepType.Scroll);
        scroll.MergedCount.Should().Be(2);
        scroll.ScrollDelta.Should().Be(50);
    }

    [Fact]
    public void TryAccept_ConsecutiveKeystrokes_MergeOnTick()
    {
        var f = new EventNoiseFilter();
        f.TryAccept(new RawInputEvent(InputEventKind.KeyDown, 0, 0, 1000, virtualKey: 0x41), out _);
        f.TryAccept(new RawInputEvent(InputEventKind.KeyDown, 0, 0, 1500, virtualKey: 0x42), out _);

        var typed = f.Tick(2501);

        typed.Should().NotBeNull();
        typed!.Type.Should().Be(StepType.Type);
        typed.MergedCount.Should().Be(2);
    }

    [Fact]
    public void TryAccept_DragBeyondThreshold_ProducesDragAction()
    {
        var f = new EventNoiseFilter();
        f.TryAccept(new RawInputEvent(InputEventKind.MouseLeftDown, 100, 100, 1000), out _);
        bool ok = f.TryAccept(new RawInputEvent(InputEventKind.MouseLeftUp, 200, 200, 1100), out var action);

        ok.Should().BeTrue();
        action!.Type.Should().Be(StepType.Drag);
        action.Point.Should().Be(new PointI(100, 100));
        action.EndPoint.Should().Be(new PointI(200, 200));
    }

    [Fact]
    public void TryAccept_InjectedEvent_IsIgnored()
    {
        var f = new EventNoiseFilter();
        bool ok = f.TryAccept(new RawInputEvent(InputEventKind.MouseLeftDown, 100, 100, 1000, isInjected: true), out var action);

        ok.Should().BeFalse();
        action.Should().BeNull();
    }

    [Fact]
    public void TryAccept_IgnoredPoint_FiltersRightClick()
    {
        var f = new EventNoiseFilter();
        f.IsIgnoredPoint = p => p.X < 0;

        bool ignored = f.TryAccept(new RawInputEvent(InputEventKind.MouseRightUp, -5, 5, 1000), out var a1);
        ignored.Should().BeFalse();
        a1.Should().BeNull();

        bool ok = f.TryAccept(new RawInputEvent(InputEventKind.MouseRightUp, 5, 5, 2000), out var a2);
        ok.Should().BeTrue();
        a2!.Type.Should().Be(StepType.RightClick);
    }

    [Fact]
    public void TryAccept_RepeatedIdenticalClicks_SuppressesDuplicates()
    {
        var f = new EventNoiseFilter();
        // 显式开启压制窗口以验证该路径（产品默认 0 = 关闭，连续录制）
        f.DuplicateSuppressMs = EventNoiseFilter.DefaultDuplicateSuppressMs;
        f.ElementSignature = _ => "sig";

        void Click(int t)
        {
            f.TryAccept(new RawInputEvent(InputEventKind.MouseLeftDown, 100, 100, t), out _);
            f.TryAccept(new RawInputEvent(InputEventKind.MouseLeftUp, 100, 100, t + 10), out _);
        }

        Click(1000);
        Click(2000);
        Click(3000);

        f.SuppressedDuplicates.Should().Be(2);
    }

    [Fact]
    public void TryAccept_CombinationKey_ProducesHotkeyWithReadableHint()
    {
        var f = new EventNoiseFilter();
        int ctrlS = EventNoiseFilter.CombinationFlag | EventNoiseFilter.CtrlFlag | 0x53;

        bool ok = f.TryAccept(new RawInputEvent(InputEventKind.KeyDown, 0, 0, 1000, virtualKey: ctrlS), out var action);

        ok.Should().BeTrue();
        action!.Type.Should().Be(StepType.Hotkey);
        action.TypedHint.Should().Be("Ctrl+S");
    }
}
