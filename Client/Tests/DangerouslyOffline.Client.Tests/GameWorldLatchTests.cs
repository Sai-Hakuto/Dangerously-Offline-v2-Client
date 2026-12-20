using DangerouslyOffline.Client;
using Xunit;

namespace DangerouslyOffline.Client.Tests;

/// <summary>Owner report 2026-11-10: the terminal opened in the main menu and on the loading screen. The gate the add-on reads.</summary>
public sealed class GameWorldLatchTests
{
    [Fact]
    public void UnknownUntilSampledThenOutUntilAStableInGame()
    {
        var latch = new GameWorldLatch();
        Assert.Equal(GameWorldLatch.Unknown, latch.State);
        Assert.Equal(GameWorldLatch.OutOfWorld, latch.Observe("MainMenu", "MainMenu"));
        Assert.Equal(GameWorldLatch.OutOfWorld, latch.Observe("MainMenu", "ContinueMenu"));
        Assert.Equal(GameWorldLatch.OutOfWorld, latch.Observe("ContinueMenu", "ContinueMenu"));
        // The world load (loading screen with the tips) is not in the world yet.
        Assert.Equal(GameWorldLatch.OutOfWorld, latch.Observe("ContinueMenu", "InGame"));
        Assert.Equal(GameWorldLatch.InWorld, latch.Observe("InGame", "InGame"));
    }

    [Fact]
    public void AnUnknownFirstTransitionIsOut()
    {
        var latch = new GameWorldLatch();
        Assert.Equal(GameWorldLatch.OutOfWorld, latch.Observe("Startup", "Login"));
    }

    [Theory]
    [InlineData("MainMenu")]
    [InlineData("ContinueMenu")]
    [InlineData("FailedToConnect")]
    public void LeavingForTheFrontEndClosesAtOnce(string target)
    {
        var latch = new GameWorldLatch();
        latch.Observe("InGame", "InGame");
        Assert.Equal(GameWorldLatch.OutOfWorld, latch.Observe("InGame", target));
        Assert.Equal(GameWorldLatch.OutOfWorld, latch.Observe(target, target));
        Assert.Equal(GameWorldLatch.InWorld, latch.Observe("InGame", "InGame"));
    }

    [Fact]
    public void AnInGameTransitionKeepsTheStateButAStableOtherStateIsOut()
    {
        var latch = new GameWorldLatch();
        latch.Observe("InGame", "InGame");
        Assert.Equal(GameWorldLatch.InWorld, latch.Observe("InGame", "SomeTransition"));
        Assert.Equal(GameWorldLatch.InWorld, latch.Observe("SomeTransition", "InGame"));
        Assert.Equal(GameWorldLatch.OutOfWorld, latch.Observe("SomeTransition", "SomeTransition"));
        Assert.Equal(GameWorldLatch.OutOfWorld, latch.Observe("SomeTransition", "InGame"));
        Assert.Equal(GameWorldLatch.InWorld, latch.Observe("InGame", "InGame"));
    }
}
