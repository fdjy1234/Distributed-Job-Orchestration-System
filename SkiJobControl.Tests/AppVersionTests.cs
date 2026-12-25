using SkiJobControl.Core;

namespace SkiJobControl.Tests;

public class AppVersionTests
{
    [Theory]
    [InlineData("1.2.3", "1.2.3")]
    [InlineData("1.2.3-rc.1+0123456789abcdef0123456789abcdef01234567", "1.2.3-rc.1+0123456")]
    [InlineData("1.2.3+local", "1.2.3+local")]
    [InlineData(null, "unknown")]
    public void Shorten_KeepsTheStartOfTheCommit(string? informationalVersion, string expected) =>
        Assert.Equal(expected, AppVersion.Shorten(informationalVersion));

    [Fact]
    public void BuildThatIsNotARelease_SaysSo() => Assert.StartsWith("0.0.0-dev", AppVersion.Current);
}
