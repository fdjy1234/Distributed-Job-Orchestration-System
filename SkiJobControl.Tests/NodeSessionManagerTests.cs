using SkiJobControl.Console.Services;
using SkiJobControl.Protos;
using Grpc.Core;
using Moq;

namespace SkiJobControl.Tests;

public class NodeSessionManagerTests
{
    [Fact]
    public void Register_ShouldAddNodeToActiveNodes()
    {
        // Arrange
        var manager = new NodeSessionManager();
        var mockWriter = new Mock<IServerStreamWriter<ControlCommand>>();

        // Act
        manager.Register("node_1", mockWriter.Object);

        // Assert
        Assert.Contains("node_1", manager.GetActiveNodes());
    }

    [Fact]
    public async Task SendCommandAsync_ShouldReturnFalse_WhenNodeNotRegistered()
    {
        // Arrange
        var manager = new NodeSessionManager();
        var command = new ControlCommand { CommandId = "cmd_1" };

        // Act
        var result = await manager.SendCommandAsync("unknown_node", command);

        // Assert
        Assert.False(result);
    }

    [Fact]
    public void Unregister_WithStaleWriter_ShouldKeepNewSession()
    {
        var manager = new NodeSessionManager();
        var oldWriter = new Mock<IServerStreamWriter<ControlCommand>>().Object;
        var newWriter = new Mock<IServerStreamWriter<ControlCommand>>().Object;

        manager.Register("node_1", oldWriter);
        manager.Register("node_1", newWriter);
        manager.Unregister("node_1", oldWriter);

        Assert.Contains("node_1", manager.GetActiveNodes());
    }

    [Fact]
    public async Task SendCommandAsync_ConcurrentCalls_AreSerialized()
    {
        var manager = new NodeSessionManager();
        int inFlight = 0, maxInFlight = 0;
        var writer = new Mock<IServerStreamWriter<ControlCommand>>();
        writer.Setup(w => w.WriteAsync(It.IsAny<ControlCommand>())).Returns(async () =>
        {
            var n = Interlocked.Increment(ref inFlight);
            InterlockedMax(ref maxInFlight, n);
            await Task.Delay(10);
            Interlocked.Decrement(ref inFlight);
        });
        writer.Setup(w => w.WriteAsync(It.IsAny<ControlCommand>(), It.IsAny<CancellationToken>()))
              .Returns<ControlCommand, CancellationToken>((c, _) => writer.Object.WriteAsync(c));
        manager.Register("node_1", writer.Object);

        var results = await Task.WhenAll(Enumerable.Range(0, 10)
            .Select(i => manager.SendCommandAsync("node_1", new ControlCommand { CommandId = $"c{i}" })));

        Assert.All(results, Assert.True);
        Assert.Equal(1, maxInFlight);
    }

    [Fact]
    public async Task SendCommandAsync_WhenWriteFails_UnregistersNode()
    {
        var manager = new NodeSessionManager();
        var writer = new Mock<IServerStreamWriter<ControlCommand>>();
        writer.Setup(w => w.WriteAsync(It.IsAny<ControlCommand>())).ThrowsAsync(new InvalidOperationException());
        writer.Setup(w => w.WriteAsync(It.IsAny<ControlCommand>(), It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException());
        manager.Register("node_1", writer.Object);

        var result = await manager.SendCommandAsync("node_1", new ControlCommand());

        Assert.False(result);
        Assert.DoesNotContain("node_1", manager.GetActiveNodes());
    }

    [Fact]
    public void Register_ReturnsReplacedPeer_WhenNodeIdAlreadyConnected()
    {
        var manager = new NodeSessionManager();
        var writer = new Mock<IServerStreamWriter<ControlCommand>>().Object;

        Assert.Null(manager.Register("node_1", writer, "10.0.0.1:1"));
        Assert.Equal("10.0.0.1:1", manager.Register("node_1", writer, "10.0.0.2:2"));
        Assert.True(manager.TryGetNode("node_1", out var info));
        Assert.Equal("10.0.0.2:2", info.Peer);
    }

    [Fact]
    public void RemoveStaleNodes_RemovesOnlyNodesWithoutRecentStatus()
    {
        var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider();
        var manager = new NodeSessionManager(time);
        var writer = new Mock<IServerStreamWriter<ControlCommand>>().Object;
        manager.Register("stale", writer);
        manager.Register("fresh", writer);

        time.Advance(TimeSpan.FromSeconds(20));
        manager.UpdateStatus("fresh", new NodeStatus { NodeId = "fresh" });
        var removed = manager.RemoveStaleNodes(TimeSpan.FromSeconds(15));

        Assert.Equal(["stale"], removed);
        Assert.Equal(["fresh"], manager.GetActiveNodes());
    }

    private static void InterlockedMax(ref int target, int value)
    {
        int current;
        while ((current = target) < value && Interlocked.CompareExchange(ref target, value, current) != current) { }
    }
}
