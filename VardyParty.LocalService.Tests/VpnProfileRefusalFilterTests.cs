using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using VardyParty.LocalService.Compute;

namespace VardyParty.LocalService.Tests;

public sealed class VpnProfileRefusalFilterTests
{
    private static async Task<int> StatusOfAsync(EndpointFilterDelegate next)
    {
        var filter = new VpnProfileRefusalFilter(NullLogger<VpnProfileRefusalFilter>.Instance);
        var http = new DefaultHttpContext { RequestServices = new ServiceCollection().AddLogging().BuildServiceProvider() };
        var result = await filter.InvokeAsync(EndpointFilterInvocationContext.Create(http), next);
        await ((IResult)result!).ExecuteAsync(http);
        return http.Response.StatusCode;
    }

    [Fact]
    public async Task InvokeAsync_WhenTheRouteThrowsNotPermitted_AnswersForbidden()
    {
        // Arrange
        EndpointFilterDelegate next = _ => throw new VpnProfileNotPermittedException();

        // Act
        var status = await StatusOfAsync(next);

        // Assert
        Assert.Equal(StatusCodes.Status403Forbidden, status);
    }

    [Fact]
    public async Task InvokeAsync_WhenTheRouteThrowsAnythingElse_DoesNotSwallowIt()
    {
        // Arrange
        EndpointFilterDelegate next = _ => throw new InvalidOperationException("VPN profile could not be sealed for the local-service account.");

        // Act
        var act = () => StatusOfAsync(next);

        // Assert
        await Assert.ThrowsAsync<InvalidOperationException>(act);
    }

    [Fact]
    public async Task InvokeAsync_WhenTheRouteSucceeds_PassesTheResultThrough()
    {
        // Arrange
        EndpointFilterDelegate next = _ => ValueTask.FromResult<object?>(Results.Ok());

        // Act
        var status = await StatusOfAsync(next);

        // Assert
        Assert.Equal(StatusCodes.Status200OK, status);
    }
}
