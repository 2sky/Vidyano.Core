using System.Net;
using System.Net.Http;
using Vidyano;
using Xunit;

namespace Vidyano.Script.Tests;

/// <summary>
/// At the service's ErrorStatusCodes Strict/Paranoid levels a refusal answers 404/403 with the usual JSON body.
/// The client must surface that body's message, not only the status.
/// </summary>
public sealed class RefusalStatusTests
{
    private sealed class FixedHandler(HttpStatusCode status, string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body) });
    }

    private static Client CreateClient(HttpStatusCode status, string body) =>
        new(new HttpClient(new FixedHandler(status, body))) { Uri = "https://test.local/" };

    [Fact]
    public async Task RefusalWithAStatus_SurfacesItsMessage()
    {
        var client = CreateClient(HttpStatusCode.Forbidden, """{"exception":"You have no right to do this."}""");

        var ex = await Assert.ThrowsAnyAsync<Exception>(() => client.SignInUsingCredentialsAsync("admin", "password"));

        Assert.Equal("You have no right to do this.", ex.Message);
    }

    [Theory]
    [InlineData("<html>Not Found</html>")]
    [InlineData("{\"result\":1}")]
    public async Task StatusWithoutAJsonException_KeepsTheStatusMessage(string body)
    {
        var client = CreateClient(HttpStatusCode.NotFound, body);

        var ex = await Assert.ThrowsAnyAsync<Exception>(() => client.SignInUsingCredentialsAsync("admin", "password"));

        Assert.Equal("error, status: NotFound", ex.Message);
    }
}
