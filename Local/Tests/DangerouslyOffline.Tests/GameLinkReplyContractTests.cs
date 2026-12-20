using System.Text.Json;
using DangerouslyOffline.Core;
using Xunit;

namespace DangerouslyOffline.Tests;

public sealed class GameLinkReplyContractTests
{
    [Theory]
    [InlineData("binary")]
    [InlineData("empty-binary")]
    [InlineData("conditional")]
    [InlineData("xml")]
    public async Task RemoteReplyReachesTheNativeAdapterWithoutLosingItsBodyOrValidators(string kind)
    {
        var expected = kind switch
        {
            "binary" => new NativeDataReply(200, "", 1700000000, [0, 255, 128, 1], "image/dds"),
            "empty-binary" => new NativeDataReply(200, "", Binary: [], ContentType: "application/octet-stream"),
            "conditional" => new NativeDataReply(304, "", 1700000000),
            _ => new NativeDataReply(200, "<news>synthetic</news>")
        };
        // Independent wire fixture: it deliberately includes fields older link readers silently discarded.
        var wire = JsonSerializer.SerializeToUtf8Bytes(new
        {
            status = expected.Status, payload = expected.Payload, binary = expected.Binary,
            contentType = expected.ContentType, lastModified = expected.LastModified
        });
        var reply = JsonSerializer.Deserialize(wire, GameLinkJson.Default.GameLinkReply)!;
        var root = Path.Combine(Path.GetTempPath(), "edo-link-reply-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            using var data = NativeGameBridge.Create(Path.Combine(root, "data.bridge"));
            using var world = NativeGameBridge.Create(Path.Combine(root, "world.bridge"), true);
            using var stop = new CancellationTokenSource();
            // Dedicated threads: on a loaded thread pool a pooled pump or call started seconds late and the 10 s wait below ran out.
            var pump = Task.Factory.StartNew(() =>
            {
                while (!stop.IsCancellationRequested)
                {
                    if (data.TryRead(out var id, out var request))
                    {
                        Assert.Equal("data", request!.Kind);
                        data.Reply(id, reply);
                    }
                    if (world.TryRead(out id, out request))
                    {
                        Assert.Equal("exchange", request!.Kind);
                        world.Reply(id, new(200, Datagrams: []));
                    }
                    Thread.Sleep(1);
                }
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            try
            {
                await using var game = new OnlineNativeGameData(root);
                var actual = await Task.Factory.StartNew(() => game.InvokeAsync("GET", "/synthetic", new Dictionary<string, string>(), []),
                    CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap().WaitAsync(TimeSpan.FromSeconds(10));
                Assert.Equal(expected.Status, actual.Status);
                Assert.Equal(expected.Payload, actual.Payload);
                Assert.Equal(expected.Binary, actual.Binary);
                Assert.Equal(expected.LastModified, actual.LastModified);
                Assert.Equal(expected.ContentType, actual.ContentType);
                Assert.Equal(expected.Body(), actual.Body());
                Assert.Equal(expected.ResponseContentType, actual.ResponseContentType);
            }
            finally { stop.Cancel(); await pump; }
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void LegacyTextReplyStillDeserializesWithoutMetadata()
    {
        var reply = JsonSerializer.Deserialize("{\"status\":201,\"payload\":\"legacy\",\"datagrams\":null}", GameLinkJson.Default.GameLinkReply)!;
        Assert.Equal(201, reply.Status);
        Assert.Equal("legacy", reply.Payload);
        Assert.Null(reply.Datagrams);
    }

    [Fact]
    public void ServerMappingPreservesBinaryAndTextReplyKinds()
    {
        var binary = GameLinkReply.FromNative(new(206, "", 1700000000, [0, 255, 128, 1], "image/dds"));
        Assert.Equal(206, binary.Status);
        Assert.Equal(new byte[] { 0, 255, 128, 1 }, binary.Binary);
        Assert.Equal("image/dds", binary.ContentType);
        Assert.Equal(1700000000L, binary.LastModified);
        Assert.Null(binary.Datagrams);
        var text = GameLinkReply.FromNative(new(404, "synthetic missing resource"));
        Assert.Equal(404, text.Status);
        Assert.Null(text.Binary);
        Assert.Null(text.LastModified);
        Assert.Equal("synthetic missing resource", text.Payload);
    }

    [Fact]
    public void AbsentNewFieldsKeepTheLegacyWireShapeAndDatagrams()
    {
        Assert.Equal("{\"status\":201,\"payload\":\"legacy\",\"datagrams\":null}",
            JsonSerializer.Serialize(new GameLinkReply(201, "legacy"), GameLinkJson.Default.GameLinkReply));
        var reply = new GameLinkReply(200, Datagrams: [new(45000, 47000, [0, 1, 255])]);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(reply, GameLinkJson.Default.GameLinkReply);
        var decoded = JsonSerializer.Deserialize(bytes, GameLinkJson.Default.GameLinkReply)!;
        var packet = Assert.Single(decoded.Datagrams!);
        Assert.Equal((ushort)45000, packet.ClientPort);
        Assert.Equal((ushort)47000, packet.Port);
        Assert.Equal(new byte[] { 0, 1, 255 }, packet.Payload);
        using var document = JsonDocument.Parse(bytes);
        Assert.False(document.RootElement.TryGetProperty("binary", out _));
        Assert.False(document.RootElement.TryGetProperty("contentType", out _));
        Assert.False(document.RootElement.TryGetProperty("lastModified", out _));
    }
}
