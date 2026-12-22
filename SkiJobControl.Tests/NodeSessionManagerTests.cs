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

    [Fact]
    public void RemoveStaleNodes_ClosesOnlyTheStaleSessionsStream()
    {
        var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider();
        var manager = new NodeSessionManager(time);
        var writer = new Mock<IServerStreamWriter<ControlCommand>>().Object;
        using var staleCloser = new SessionCloser();
        using var freshCloser = new SessionCloser();
        manager.Register("stale", writer, closer: staleCloser);
        manager.Register("fresh", writer, closer: freshCloser);

        time.Advance(TimeSpan.FromSeconds(20));
        manager.UpdateStatus("fresh", new NodeStatus { NodeId = "fresh" });
        manager.RemoveStaleNodes(TimeSpan.FromSeconds(15));

        Assert.True(staleCloser.Token.IsCancellationRequested);
        Assert.Equal(SessionCloseReason.Stale, staleCloser.Reason);
        Assert.False(freshCloser.Token.IsCancellationRequested);
        Assert.Null(freshCloser.Reason);
    }

    [Fact]
    public void RemoveStaleNodes_WhenCallAlreadyDisposedItsCloser_DoesNotThrow()
    {
        var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider();
        var manager = new NodeSessionManager(time);
        var closer = new SessionCloser();
        manager.Register("node_1", new Mock<IServerStreamWriter<ControlCommand>>().Object, closer: closer);
        closer.Dispose();

        time.Advance(TimeSpan.FromSeconds(20));

        Assert.Equal(["node_1"], manager.RemoveStaleNodes(TimeSpan.FromSeconds(15)));
    }

    private static Mock<IServerStreamWriter<ControlCommand>> FailingWriter()
    {
        var writer = new Mock<IServerStreamWriter<ControlCommand>>();
        writer.Setup(w => w.WriteAsync(It.IsAny<ControlCommand>())).ThrowsAsync(new InvalidOperationException());
        writer.Setup(w => w.WriteAsync(It.IsAny<ControlCommand>(), It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException());
        return writer;
    }

    [Fact]
    public async Task SendCommandAsync_WhenWriteFails_ClosesTheSessionsStream()
    {
        var manager = new NodeSessionManager();
        using var closer = new SessionCloser();
        manager.Register("node_1", FailingWriter().Object, closer: closer);

        Assert.False(await manager.SendCommandAsync("node_1", new ControlCommand()));

        Assert.True(closer.Token.IsCancellationRequested);
        Assert.Equal(SessionCloseReason.CommandWriteFailed, closer.Reason);
    }

    [Fact]
    public async Task SendCommandAsync_WhenWriteFailsAfterReconnect_LeavesTheNewSessionOpen()
    {
        // The command was routed to the old session, but the node re-registered before the write failed.
        var manager = new NodeSessionManager();
        using var oldCloser = new SessionCloser();
        using var newCloser = new SessionCloser();
        var gate = new TaskCompletionSource();
        var oldWriter = new Mock<IServerStreamWriter<ControlCommand>>();
        oldWriter.Setup(w => w.WriteAsync(It.IsAny<ControlCommand>(), It.IsAny<CancellationToken>()))
                 .Returns(async () => { await gate.Task; throw new InvalidOperationException(); });
        manager.Register("node_1", oldWriter.Object, closer: oldCloser);

        var send = manager.SendCommandAsync("node_1", new ControlCommand());
        manager.Register("node_1", new Mock<IServerStreamWriter<ControlCommand>>().Object, closer: newCloser);
        gate.SetResult();

        Assert.False(await send);
        Assert.Contains("node_1", manager.GetActiveNodes());
        Assert.False(newCloser.Token.IsCancellationRequested);
        Assert.Null(oldCloser.Reason);
    }

    [Fact]
    public void SessionCloser_KeepsTheFirstReason_AndToleratesDisposal()
    {
        var closer = new SessionCloser();
        closer.Close(SessionCloseReason.Stale);
        closer.Close(SessionCloseReason.CommandWriteFailed);
        Assert.Equal(SessionCloseReason.Stale, closer.Reason);

        closer.Dispose();
        closer.Close(SessionCloseReason.CommandWriteFailed);
    }

    [Fact]
    public void SessionCloser_IsCancelledWithTheCall_WithoutAReason()
    {
        using var call = new CancellationTokenSource();
        using var closer = new SessionCloser(call.Token);
        call.Cancel();
        Assert.True(closer.Token.IsCancellationRequested);
        Assert.Null(closer.Reason);
    }

    private static void InterlockedMax(ref int target, int value)
    {
        int current;
        while ((current = target) < value && Interlocked.CompareExchange(ref target, value, current) != current) { }
    }
}
