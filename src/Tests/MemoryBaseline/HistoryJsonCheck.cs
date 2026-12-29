using Dapper;
using Microsoft.Data.Sqlite;
using STranslate.Core;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MemoryBaseline;

internal static class HistoryJsonCheck
{
    internal static void Run(string samples)
    {
        if (typeof(HistoryModel).Assembly.GetCustomAttribute<AssemblyConfigurationAttribute>()?.Configuration != "Release")
            throw new InvalidOperationException();

        var sampleHash = BaselineSamples.Verify(samples);
        var input = ReadHistory(samples);
        if (input.Length != BaselineSamples.Rows) throw new InvalidDataException();
        var rows = Array.ConvertAll(input, _ => new HistoryModel());
        var output = new string[rows.Length];

        // 同一线程连续执行，保留首次调用成本。取数、模型构造、计数和逐条校验均在区间外。
        var deserialize = Measure(() =>
        {
            for (var i = 0; i < rows.Length; i++)
                rows[i].RawData = input[i];
        });
        var serialize = Measure(() =>
        {
            for (var i = 0; i < rows.Length; i++)
                output[i] = rows[i].RawData;
        });

        var results = rows.Sum(row => row.Data.Count);
        if (results != BaselineSamples.Results) throw new InvalidDataException();
        var outputHash = VerifyRows(input, rows, output);
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            SamplesSha256 = sampleHash,
            Rows = rows.Length,
            Results = results,
            DeserializeBytes = deserialize.Bytes,
            DeserializeMs = deserialize.Ms,
            SerializeBytes = serialize.Bytes,
            SerializeMs = serialize.Ms,
            OutputSha256 = outputHash
        }));
    }

    private static string[] ReadHistory(string samples)
    {
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(samples, BaselineSamples.Database),
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        }.ToString());
        return db.Query<string>("SELECT RawData FROM History ORDER BY Id").ToArray();
    }

    private static (long Bytes, double Ms) Measure(Action action)
    {
        var before = GC.GetAllocatedBytesForCurrentThread();
        var start = Stopwatch.GetTimestamp();
        action();
        var elapsed = Stopwatch.GetElapsedTime(start);
        return (GC.GetAllocatedBytesForCurrentThread() - before, elapsed.TotalMilliseconds);
    }

    private static string VerifyRows(string[] input, HistoryModel[] rows, string[] output)
    {
        // 用独立于发布包的样本规则还原输入，再按历史写入规则核对输出（保留空字段）。
        var sampleOptions = BaselineSamples.CreateHistoryJsonOptions();
        var writeOptions = new JsonSerializerOptions(sampleOptions) { DefaultIgnoreCondition = JsonIgnoreCondition.Never };
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        for (var i = 0; i < rows.Length; i++)
        {
            if (JsonSerializer.Serialize(rows[i].Data, sampleOptions) != input[i] ||
                JsonSerializer.Serialize(rows[i].Data, writeOptions) != output[i])
                throw new InvalidDataException();
            hash.AppendData(Encoding.UTF8.GetBytes(output[i]));
            hash.AppendData("\n"u8);
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }
}
