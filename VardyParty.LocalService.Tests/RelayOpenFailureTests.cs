using VardyParty.LocalService.Compute;
using Xunit;

namespace VardyParty.LocalService.Tests;

public sealed class RelayOpenFailureTests
{
    [Theory]
    [InlineData("""{"t":"open-failed","id":1,"reason":"dns"}""", "DNS lookup failed")]
    [InlineData("""{"t":"open-failed","id":1,"reason":"refused"}""", "connection refused")]
    [InlineData("""{"t":"open-failed","id":1,"reason":"timeout"}""", "connect timed out")]
    [InlineData("""{"t":"open-failed","id":1,"reason":"no-route"}""", "no route to host")]
    [InlineData("""{"t":"open-failed","id":1,"reason":"something else"}""", "reason not recognised")]
    [InlineData("""{"t":"open-failed","id":1,"reason":7}""", "reason not recognised")]
    [InlineData("""{"t":"open-failed","id":1,"reason":null}""", null)]
    [InlineData("""{"t":"open-failed","id":1}""", null)]
    public void Describe_TurnsOnlyKnownReasonsIntoWords(string json, string? expected)
    {
        // Arrange
        var frame = RelayFrames.Parse(json);

        // Act
        var described = RelayOpenFailure.Describe(frame);

        // Assert
        Assert.Equal(expected, described);
    }
}
