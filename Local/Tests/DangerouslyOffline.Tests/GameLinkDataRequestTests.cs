using System.Text.Json;
using DangerouslyOffline.Core;
using Xunit;

namespace DangerouslyOffline.Tests;

/// <summary>The one "data" request shape the server accepts (OnlineGameHost.ExecuteAsync uses <see cref="GameLinkRequest.IsDataShape"/>).</summary>
public sealed class GameLinkDataRequestTests
{
    /// <summary>Owner run 2026-11-16: the navigator executor polled with a request without a body; the server answered 400 to every poll.</summary>
    [Fact]
    public void ADataGetBuiltByTheFactoryKeepsAnEmptyBodyOverTheWire()
    {
        var request=GameLinkRequest.Data("GET","/2.0/elite/edo/navprobe",new(){["seq"]="0"});
        Assert.NotNull(request.Body);
        Assert.Empty(request.Body!);
        var wire=JsonSerializer.Serialize(request,GameLinkJson.Default.GameLinkRequest);
        var read=JsonSerializer.Deserialize(wire,GameLinkJson.Default.GameLinkRequest)!;
        Assert.True(GameLinkRequest.IsDataShape(read));
        Assert.Equal("data",read.Kind);
        Assert.Equal("0",read.Fields!["seq"]);
        Assert.Empty(read.Body!);
    }

    [Fact]
    public void TheServerShapeCheckRefusesAMissingBodyOrFieldsAndAnyDatagram()
    {
        // The old navigator poll: no body. Over the wire it stays null and the server refuses it.
        var bodiless=new GameLinkRequest("data","GET","/2.0/elite/edo/navprobe",new(){["seq"]="0"});
        var read=JsonSerializer.Deserialize(JsonSerializer.Serialize(bodiless,GameLinkJson.Default.GameLinkRequest),GameLinkJson.Default.GameLinkRequest)!;
        Assert.False(GameLinkRequest.IsDataShape(read));
        Assert.False(GameLinkRequest.IsDataShape(new("data","GET","/x",null,[])));
        Assert.False(GameLinkRequest.IsDataShape(new("data",null,"/x",[],[])));
        Assert.False(GameLinkRequest.IsDataShape(new("data","GET",null,[],[])));
        Assert.False(GameLinkRequest.IsDataShape(new("data","GET","/x",[],[],[])));
        Assert.True(GameLinkRequest.IsDataShape(new("data","PUT","/x",[],[1,2,3])));
        // A body the caller gives is kept as it is.
        byte[] body=[1,2,3];
        Assert.Same(body,GameLinkRequest.Data("PUT","/x",[],body).Body);
    }
}
