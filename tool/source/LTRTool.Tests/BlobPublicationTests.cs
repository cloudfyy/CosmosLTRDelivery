using System.Net;
using Azure.Core.Pipeline;
using Azure.Storage.Blobs;
using Serilog;

namespace CosmosLab.LTRTool.Tests;

[TestClass]
public sealed class BlobPublicationTests
{
    private const string SourceName = ".staging/backup/payload.json.gz";
    private const string TargetName = "backup/payload.json.gz";
    private const string ContainerUrl = "https://archive.blob.core.windows.net/backups";
    private static readonly LocalRecoveryFile Payload = new(
        "payload.json.gz", "no-local-payload-needed", 2, 128, new string('a', 64), 0);

    [TestMethod]
    public async Task PublishesWithConditionalServiceCopyAndNoPayloadUpload()
    {
        using var transport = new BlobTransport(
            request => Head(request, TargetName, new HttpResponseMessage(HttpStatusCode.NotFound)),
            request => Head(request, SourceName, Properties("\"staged\"")),
            request =>
            {
                Assert.AreEqual(HttpMethod.Put, request.Method);
                Assert.AreEqual($"{ContainerUrl}/{TargetName}", request.RequestUri!.AbsoluteUri);
                Assert.AreEqual($"{ContainerUrl}/{SourceName}",
                    request.Headers.GetValues("x-ms-copy-source").Single());
                Assert.AreEqual("\"staged\"", request.Headers.GetValues("x-ms-source-if-match").Single());
                Assert.AreEqual("*", request.Headers.GetValues("If-None-Match").Single());
                Assert.AreEqual(0L, request.Content?.Headers.ContentLength ?? 0L);
                return CopyResponse(HttpStatusCode.Accepted, "success");
            },
            request => Head(request, TargetName, Properties("\"published\"", "success")));
        using var logger = new LoggerConfiguration().CreateLogger();
        var leaseChecks = 0;
        var uploader = new ResumableBlobUploader(32, logger, () => leaseChecks++);

        await uploader.PromoteAsync(
            transport.Container, SourceName, TargetName, Payload, CancellationToken.None);

        Assert.AreEqual(0, transport.Remaining);
        Assert.IsGreaterThan(1, leaseChecks);
    }

    [TestMethod]
    public async Task ReusesVerifiedPendingCopyOnResumeWithoutSubmittingItAgain()
    {
        using var transport = new BlobTransport(
            request => Head(request, TargetName, Properties("\"pending\"", "pending")),
            request => Head(request, TargetName, Properties("\"published\"", "success")));
        using var logger = new LoggerConfiguration().CreateLogger();
        var uploader = new ResumableBlobUploader(32, logger);

        await uploader.PromoteAsync(
            transport.Container, SourceName, TargetName, Payload, CancellationToken.None);

        Assert.AreEqual(0, transport.Remaining);
    }

    [TestMethod]
    [DataRow("failed", true)]
    [DataRow("success", false)]
    public async Task FailedCopyOrMismatchedMetadataBlocksPublication(string status, bool matchingHash)
    {
        using var transport = new BlobTransport(
            request => Head(request, TargetName, new HttpResponseMessage(HttpStatusCode.NotFound)),
            request => Head(request, SourceName, Properties("\"staged\"")),
            _ => CopyResponse(HttpStatusCode.Accepted, "pending"),
            request => Head(request, TargetName, Properties("\"copied\"", status, matchingHash)));
        using var logger = new LoggerConfiguration().CreateLogger();
        var uploader = new ResumableBlobUploader(32, logger);

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => uploader.PromoteAsync(
            transport.Container, SourceName, TargetName, Payload, CancellationToken.None));

        Assert.Contains("did not verify", error.Message, StringComparison.Ordinal);
        Assert.AreEqual(0, transport.Remaining);
    }

    private static HttpResponseMessage Head(
        HttpRequestMessage request, string blobName, HttpResponseMessage response)
    {
        Assert.AreEqual(HttpMethod.Head, request.Method);
        Assert.AreEqual($"{ContainerUrl}/{blobName}", request.RequestUri!.AbsoluteUri);
        return response;
    }

    private static HttpResponseMessage Properties(
        string etag, string? copyStatus = null, bool matchingHash = true)
    {
        var response = copyStatus is null
            ? new HttpResponseMessage(HttpStatusCode.OK)
            : CopyResponse(HttpStatusCode.OK, copyStatus);
        response.Headers.Add("ETag", etag);
        response.Headers.Add("x-ms-blob-type", "BlockBlob");
        response.Headers.Add("x-ms-meta-ltrsha256", matchingHash ? Payload.Sha256 : new string('b', 64));
        response.Headers.Add("x-ms-meta-ltrbytecount", "128");
        response.Content = new ByteArrayContent([]);
        response.Content.Headers.ContentLength = 128;
        response.Content.Headers.LastModified = DateTimeOffset.UnixEpoch;
        return response;
    }

    private static HttpResponseMessage CopyResponse(HttpStatusCode status, string copyStatus)
    {
        var response = new HttpResponseMessage(status);
        response.Headers.Add("x-ms-copy-id", "copy-1");
        response.Headers.Add("x-ms-copy-status", copyStatus);
        response.Headers.Add("x-ms-copy-source", $"{ContainerUrl}/{SourceName}");
        return response;
    }

    private sealed class BlobTransport : IDisposable
    {
        private readonly Handler handler;
        private readonly HttpClient client;

        public BlobTransport(params Func<HttpRequestMessage, HttpResponseMessage>[] replies)
        {
            handler = new Handler(replies);
            client = new HttpClient(handler);
            Container = new BlobContainerClient(new Uri(ContainerUrl), new BlobClientOptions
            {
                Transport = new HttpClientTransport(client),
                Retry = { MaxRetries = 0 }
            });
        }

        public BlobContainerClient Container { get; }
        public int Remaining => handler.Replies.Count;
        public void Dispose() => client.Dispose();

        private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage>[] replies) : HttpMessageHandler
        {
            public Queue<Func<HttpRequestMessage, HttpResponseMessage>> Replies { get; } = new(replies);

            protected override Task<HttpResponseMessage> SendAsync(
                HttpRequestMessage request, CancellationToken cancellationToken)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!Replies.TryDequeue(out var reply))
                {
                    throw new InvalidOperationException("Unexpected Blob request.");
                }
                return Task.FromResult(reply(request));
            }
        }
    }
}
