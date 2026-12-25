using STranslate.Core;
using STranslate.Plugin;
using System.Diagnostics;
using System.Globalization;
using Xunit.Abstractions;

namespace STranslate.Tests;

// 单独筛选本类，使用 Release 和详细控制台日志复测。进程分配量包含后台发布，不与其他测试并行计量。
public class StreamingTranslationAllocationTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReplayFixedStreamThroughVisibleResult(bool openAI)
    {
        var chunks = Enumerable.Range(0, 1024).Select(i => i.ToString("D4", CultureInfo.InvariantCulture)).ToArray();
        var expected = string.Concat(chunks);
        var frames = chunks.Select(StreamingTranslationFixture.Delta).ToArray();
        async IAsyncEnumerable<string> Replay()
        {
            await Task.CompletedTask;
            foreach (var frame in frames) yield return frame;
        }

        using var fixture = new StreamingTranslationFixture(openAI, Replay);
        var plugin = fixture.Plugin;
        var flow = new TranslationResultCoordinator(key => key);
        var updates = 0;
        string? firstText = null;
        long firstTimestamp = 0;
        plugin.TransResult.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName != nameof(TranslateResult.Text)) return;
            if (++updates != 1) return;
            firstTimestamp = Stopwatch.GetTimestamp();
            firstText = plugin.TransResult.Text;
        };

        // 先完整预热一次。重置旧译文、构造输入和校验结果均在计量区间外。
        for (var round = 0; round < 2; round++)
        {
            var operation = flow.BeginAutomaticOperation("input", LangEnum.English, LangEnum.ChineseSimplified, default);
            Assert.True(operation.TryPrepare(plugin));
            updates = 0;
            firstText = null;
            var before = GC.GetTotalAllocatedBytes(precise: true);
            var start = Stopwatch.GetTimestamp();
            var result = await operation.TranslateAsync(plugin, operation.SourceLang, operation.TargetLang);
            var elapsed = Stopwatch.GetElapsedTime(start);
            var allocated = GC.GetTotalAllocatedBytes(precise: true) - before;

            Assert.True(result.IsSuccess, result.Text);
            Assert.Equal(chunks[0], firstText);
            Assert.InRange(updates, 2, chunks.Length);
            Assert.Equal(expected, result.Text);
            Assert.Equal(expected, plugin.TransResult.Text);
            if (round == 0) continue;

            var first = Stopwatch.GetElapsedTime(start, firstTimestamp);
            output.WriteLine($"STREAM54 {(openAI ? "OpenAI" : "BigModel")} chars={expected.Length} chunks={chunks.Length} " +
                $"updates={updates} bytes={allocated} firstUs={first.TotalMicroseconds:F1} totalUs={elapsed.TotalMicroseconds:F1}");
        }
    }
}
