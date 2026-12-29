using System.Runtime.InteropServices;
using STranslate.Helpers;

namespace STranslate.Tests;

public class UiaTextReaderTests
{
    [Fact]
    public async Task ReadsSelectionOnMtaWorker()
    {
        var reader = new UiaTextReader(() =>
        {
            Assert.Equal(ApartmentState.MTA, Thread.CurrentThread.GetApartmentState());
            return "  模型名称\n";
        });

        Assert.Equal("模型名称", await reader.TryGetSelectedTextAsync(500));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" \r\n\t")]
    public async Task EmptySelectionReturnsNull(string? selection)
    {
        var reader = new UiaTextReader(() => selection);

        Assert.Null(await reader.TryGetSelectedTextAsync(500));
    }

    [Fact]
    public async Task ProviderFailureReturnsNull()
    {
        var reader = new UiaTextReader(() => throw new COMException("选区已失效"));

        Assert.Null(await reader.TryGetSelectedTextAsync(500));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TimeoutOrCancellationDoesNotQueueMoreReads(bool cancel)
    {
        using var cancellation = new CancellationTokenSource();
        using var release = new ManualResetEventSlim();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var reader = new UiaTextReader(() =>
        {
            Interlocked.Increment(ref calls);
            started.SetResult();
            release.Wait();
            finished.SetResult();
            return "迟到的选区";
        });

        try
        {
            var capture = reader.TryGetSelectedTextAsync(cancel ? 500 : 50, cancellation.Token);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if (cancel)
            {
                cancellation.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => capture);
            }
            else
            {
                Assert.Null(await capture.WaitAsync(TimeSpan.FromSeconds(5)));
            }

            Assert.Null(await reader.TryGetSelectedTextAsync(50));
            Assert.Equal(1, calls);
        }
        finally
        {
            release.Set();
            await finished.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task AlreadyCancelledRequestDoesNotReadSelection()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var calls = 0;
        var reader = new UiaTextReader(() => { calls++; return "选区"; });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => reader.TryGetSelectedTextAsync(500, cancellation.Token));
        Assert.Equal(0, calls);
    }

    [Fact]
    public void FindSelectionSourceWalksUpToTextPatternAncestor()
    {
        var document = new FakeNode("document", null, HasText: true, HasOwnSelection: false);
        var container = new FakeNode("container", document, HasText: false, HasOwnSelection: false);
        var button = new FakeNode("button", container, HasText: false, HasOwnSelection: false);

        var source = UiaTextReader.FindSelectionSource(
            button, n => n.Parent, n => n.HasText, n => n.HasOwnSelection);

        Assert.Same(document, source);
    }

    [Fact]
    public void FindSelectionSourceStopsAtOwnSelectionContainer()
    {
        var document = new FakeNode("document", null, HasText: true, HasOwnSelection: false);
        var list = new FakeNode("list", document, HasText: false, HasOwnSelection: true);
        var item = new FakeNode("item", list, HasText: false, HasOwnSelection: false);

        var source = UiaTextReader.FindSelectionSource(
            item, n => n.Parent, n => n.HasText, n => n.HasOwnSelection);

        Assert.Null(source);
    }

    [Fact]
    public void FindFirstNonEmptySelectionSkipsEmptyChildTextPatternAndFindsDocumentSelection()
    {
        var document = new SelectionNode("document", null, "selected in codex");
        var container = new SelectionNode("container", document, null);
        var childText = new SelectionNode("childText", container, "");

        var result = UiaTextReader.FindFirstNonEmptySelection(
            childText, n => n.Parent, n => n.SelectionText);

        Assert.Equal("selected in codex", result);
    }

    private sealed record FakeNode(string Name, FakeNode? Parent, bool HasText, bool HasOwnSelection);
    private sealed record SelectionNode(string Name, SelectionNode? Parent, string? SelectionText);
}
