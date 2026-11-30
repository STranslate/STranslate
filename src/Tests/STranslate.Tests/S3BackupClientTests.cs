using Amazon;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using STranslate.Services;

namespace STranslate.Tests;

public class S3BackupClientTests
{
    [Fact]
    public async Task ListAsyncReturnsEmptyListForEmptyPrefix()
    {
        using var client = new S3BackupClient(new StubS3Client(_ => new() { S3Objects = null }), "bucket", "STranslate/");
        Assert.Empty(await client.ListAsync());
    }

    [Fact]
    public async Task ListAsyncContinuesAfterEmptyPage()
    {
        using var client = new S3BackupClient(new StubS3Client(request => request.ContinuationToken switch
        {
            null => new() { S3Objects = null, IsTruncated = true, NextContinuationToken = "next" },
            "next" => new() { S3Objects = [new() { Key = "STranslate/backup.zip" }] },
            _ => throw new InvalidOperationException(),
        }), "bucket", "STranslate/");
        Assert.Equal("backup.zip", Assert.Single(await client.ListAsync()));
    }

    private sealed class StubS3Client(Func<ListObjectsV2Request, ListObjectsV2Response> list)
        : AmazonS3Client(new AnonymousAWSCredentials(), RegionEndpoint.USEast1)
    {
        public override Task<ListObjectsV2Response> ListObjectsV2Async(ListObjectsV2Request request, CancellationToken cancellationToken = default)
            => Task.FromResult(list(request));
    }
}
