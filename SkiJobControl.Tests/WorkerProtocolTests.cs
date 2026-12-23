using SkiJobControl.Core.Protocol;

namespace SkiJobControl.Tests;

public class WorkerProtocolTests
{
    [Fact]
    public void Message_RoundTrips()
    {
        var line = WorkerProtocol.Encode(WorkerMessage.ProgressOf("JOB_1", 42));

        Assert.StartsWith(WorkerProtocol.Prefix, line);
        Assert.True(WorkerProtocol.TryDecodeMessage(line, out var msg));
        Assert.Equal(WorkerProtocol.MsgProgress, msg.Type);
        Assert.Equal("JOB_1", msg.JobId);
        Assert.Equal(42, msg.Progress);
        Assert.Null(msg.Error);
    }

    [Fact]
    public void Command_RoundTrips()
    {
        var line = WorkerProtocol.Encode(WorkerCommand.StartJob("JOB_9", "EXEC_9"));

        Assert.True(WorkerProtocol.TryDecodeCommand(line, out var cmd));
        Assert.Equal(WorkerProtocol.CmdStartJob, cmd.Type);
        Assert.Equal("JOB_9", cmd.JobId);
        Assert.Equal("EXEC_9", cmd.ExecutionId);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("JOB_STARTED:legacy")]
    [InlineData("{\"type\":\"JobStarted\"}")]          // JSON without prefix is plain log output
    [InlineData("@ski:not json")]
    [InlineData("Running (Job X, @ski:{\"type\":\"JobFinished\"})")] // prefix not at line start
    public void NonProtocolLines_AreIgnored(string? line)
    {
        Assert.False(WorkerProtocol.TryDecodeMessage(line, out _));
        Assert.False(WorkerProtocol.TryDecodeCommand(line, out _));
    }

    [Fact]
    public void Progress_IsClamped()
    {
        Assert.Equal(100, WorkerMessage.ProgressOf("j", 250).Progress);
        Assert.Equal(0, WorkerMessage.ProgressOf("j", -5).Progress);
    }
}
