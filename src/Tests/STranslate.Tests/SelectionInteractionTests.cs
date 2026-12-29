using System.Drawing;
using STranslate.Services;
using STranslate.Views;

namespace STranslate.Tests;

public class SelectionInteractionTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MixedClicksDoNotConsumeStartOfNewPair(bool lastTwo)
    {
        var detector = new MouseSelectionGestureDetector(4, 4, 6, 6, 500);
        var p = new Point(100, 80);
        bool Click(uint t, bool beam, out bool result)
        {
            detector.OnLeftButtonDown(p, t, beam);
            return detector.TryComplete(p, beam, out _, out result);
        }
        Assert.False(Click(1000, !lastTwo, out _));
        Assert.False(Click(1130, lastTwo, out _));
        Assert.True(Click(1260, lastTwo, out var actual));
        Assert.Equal(lastTwo, actual);
    }

    [Fact]
    public void DoubleClickWithMinorMovementStaysAPointGesture()
    {
        var detector = new MouseSelectionGestureDetector(5, 5, 8, 8, 500);
        var p = new Point(140, 100);
        detector.OnLeftButtonDown(p, 100, false);
        Assert.False(detector.TryComplete(p, false, out _, out _));
        detector.OnLeftButtonDown(p, 180, false);
        Assert.True(detector.TryComplete(new(143, 100), false, out var end, out var beam));
        Assert.False(beam);
        Assert.True(detector.CompletedDoubleClick);
        Assert.True(MouseSelectionProbe.MatchesGesture([new(100, 90, 85, 20)], end, end, 6));
        detector.OnLeftButtonDown(p, 900, false);
        Assert.True(detector.TryComplete(new(210, 100), false, out _, out _));
        Assert.False(detector.CompletedDoubleClick);
    }

    [Fact]
    public void OriginalPublicSurfaceIsCallableByExistingBinaries()
    {
        Assert.NotNull(typeof(MouseSelectionService).GetMethod(nameof(MouseSelectionService.CaptureIconSelectedTextAsync), Type.EmptyTypes));
        Assert.NotNull(typeof(MouseSelectionIconWindow).GetMethod(nameof(MouseSelectionIconWindow.ShowAt), [typeof(System.Windows.Point)]));
        Assert.NotNull(typeof(MouseSelectionCompletedEventArgs).GetConstructor([typeof(Point)]));
        Assert.DoesNotContain(typeof(IMouseHookService).GetMethods(), m => m.IsAbstract && m.Name.Contains("IconWindow"));
    }
}
