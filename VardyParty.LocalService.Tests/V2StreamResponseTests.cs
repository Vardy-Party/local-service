using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using VardyParty.LocalService.Compute;

namespace VardyParty.LocalService.Tests;

public sealed class V2StreamResponseTests
{
    [Fact]
    public async Task CompleteFailureAsync_BeforeWrite_ReturnsJson500()
    {
        // Arrange
        var http = new DefaultHttpContext();
        http.Response.Body = new MemoryStream();
        var jsonOptions = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

        // Act
        var result = await V2StreamResponse.CompleteFailureAsync(http, wrote: false, jsonOptions, CancellationToken.None, "abc123");

        // Assert
        Assert.IsAssignableFrom<IStatusCodeHttpResult>(result);
        Assert.Equal(StatusCodes.Status500InternalServerError, ((IStatusCodeHttpResult)result).StatusCode);
        Assert.Empty(((MemoryStream)http.Response.Body).ToArray());
    }

    [Fact]
    public async Task CompleteFailureAsync_BeforeWrite_BodyCarriesTheCorrelationId()
    {
        // Arrange
        var http = new DefaultHttpContext();
        http.Response.Body = new MemoryStream();
        var jsonOptions = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

        // Act
        var result = await V2StreamResponse.CompleteFailureAsync(http, wrote: false, jsonOptions, CancellationToken.None, "abc123");
        http.RequestServices = new ServiceCollection().AddLogging().BuildServiceProvider();
        await result.ExecuteAsync(http);
        http.Response.Body.Position = 0;
        var body = await new StreamReader(http.Response.Body, Encoding.UTF8).ReadToEndAsync();

        // Assert
        using var json = JsonDocument.Parse(body);
        Assert.Equal("abc123", json.RootElement.GetProperty("correlationId").GetString());
        Assert.Equal(V2StreamResponse.ExecutionFailed, json.RootElement.GetProperty("error").GetString());
    }

    [Fact]
    public async Task CompleteFailureAsync_AfterWrite_ErrorLineCarriesTheCorrelationId()
    {
        // Arrange
        var http = new DefaultHttpContext();
        http.Response.Body = new MemoryStream();
        var jsonOptions = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

        // Act
        await V2StreamResponse.CompleteFailureAsync(http, wrote: true, jsonOptions, CancellationToken.None, "abc123");

        // Assert
        http.Response.Body.Position = 0;
        var body = await new StreamReader(http.Response.Body, Encoding.UTF8).ReadToEndAsync();
        Assert.Contains("\"correlationId\":\"abc123\"", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CompleteFailureAsync_AfterWrite_StaysNdjson()
    {
        // Arrange
        var http = new DefaultHttpContext();
        http.Response.Body = new MemoryStream();
        http.Response.ContentType = V2NdjsonRelay.ContentType;
        var jsonOptions = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
        await http.Response.WriteAsync("""{"type":"chips"}""" + "\n");

        // Act
        var result = await V2StreamResponse.CompleteFailureAsync(http, wrote: true, jsonOptions, CancellationToken.None, "abc123");

        // Assert
        Assert.False(result is IStatusCodeHttpResult { StatusCode: StatusCodes.Status500InternalServerError });
        http.Response.Body.Position = 0;
        var body = await new StreamReader(http.Response.Body, Encoding.UTF8).ReadToEndAsync();
        Assert.Contains("chips", body, StringComparison.Ordinal);
        Assert.Contains("\"type\":\"error\"", body, StringComparison.Ordinal);
        Assert.Contains('\n', body);
    }

    [Fact]
    public void FailureJson_CarriesTheErrorAndTheCorrelationId()
    {
        // Act
        using var json = JsonDocument.Parse(V2StreamResponse.FailureJson("relay-7"));

        // Assert
        Assert.Equal(V2StreamResponse.ExecutionFailed, json.RootElement.GetProperty("error").GetString());
        Assert.Equal("relay-7", json.RootElement.GetProperty("correlationId").GetString());
    }

    [Theory]
    [InlineData("abc123", "abc123")]
    [InlineData("  req-1.a:b_c  ", "req-1.a:b_c")]
    [InlineData("a b<c>\r\n\"d\"", "abcd")]
    public void NormalizeCorrelationId_KeepsOnlyTheAllowedCharacters(string raw, string expected)
    {
        Assert.Equal(expected, V2StreamResponse.NormalizeCorrelationId(raw));
    }

    [Fact]
    public void NormalizeCorrelationId_CutsAtTheMaximumLength()
    {
        var value = V2StreamResponse.NormalizeCorrelationId(new string('a', 500));

        Assert.Equal(V2StreamResponse.MaxCorrelationIdLength, value.Length);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("<>!!")]
    public void NormalizeCorrelationId_WhenMissingOrUnusable_GeneratesAFreshId(string? raw)
    {
        var first = V2StreamResponse.NormalizeCorrelationId(raw);
        var second = V2StreamResponse.NormalizeCorrelationId(raw);

        Assert.Equal(12, first.Length);
        Assert.NotEqual("-", first);
        Assert.NotEqual(first, second);
    }
}
