using System.Net;
using System.Net.Http;
using Newtonsoft.Json.Linq;
using Vidyano;
using Xunit;

namespace Vidyano.Script.Tests;

/// <summary>
/// SignOut must drop the session PO. CreateData sends Session on every request, so a kept Session
/// made the next sign-in carry the previous user's session (and its user-bound security token), which
/// the server rejects as tampering. Drives a real Client over a canned HTTP response.
/// </summary>
public sealed class SignOutClearsSessionTests
{
    private const string GetApplicationResponse = """
    {
      "authToken": "test-token",
      "userName": "admin",
      "application": {
        "type": "Application",
        "fullTypeName": "Vidyano.Application",
        "stateBehavior": "None",
        "attributes": [
          { "name": "Culture", "type": "String", "visibility": "Read", "value": "en-US" }
        ],
        "queries": [
          {
            "name": "ClientMessages",
            "result": {
              "columns": [ { "name": "Key", "type": "String" }, { "name": "Value", "type": "String" } ],
              "items": []
            }
          },
          {
            "name": "Actions",
            "result": {
              "columns": [
                { "name": "Name", "type": "String" },
                { "name": "DisplayName", "type": "String" },
                { "name": "IsPinned", "type": "Boolean" },
                { "name": "RefreshQueryOnCompleted", "type": "Boolean" },
                { "name": "Offset", "type": "Int32" },
                { "name": "Options", "type": "String" },
                { "name": "SelectionRule", "type": "String" }
              ],
              "items": [
                {
                  "id": "0",
                  "values": [
                    { "key": "Name", "value": "BulkEdit" },
                    { "key": "DisplayName", "value": "Bulk Edit" },
                    { "key": "IsPinned", "value": "false" },
                    { "key": "RefreshQueryOnCompleted", "value": "false" },
                    { "key": "Offset", "value": "0" },
                    { "key": "Options", "value": "" },
                    { "key": "SelectionRule", "value": "=1" }
                  ]
                }
              ]
            }
          }
        ]
      },
      "session": {
        "type": "Session",
        "fullTypeName": "Test.Session",
        "stateBehavior": "None",
        "securityToken": "token-bound-to-admin",
        "attributes": []
      }
    }
    """;

    /// <summary>Answers every request with the canned GetApplication response and records each request's URL and body.</summary>
    private sealed class RecordingHandler(string json) : HttpMessageHandler
    {
        public List<(string Url, string Body)> Requests { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content != null ? await request.Content.ReadAsStringAsync(cancellationToken) : string.Empty;
            Requests.Add((request.RequestUri!.ToString(), body));
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) };
        }
    }

    [Fact]
    public async Task SignOut_ClearsSession_SoTheNextSignInDoesNotSendIt()
    {
        var handler = new RecordingHandler(GetApplicationResponse);
        var client = new Client(new HttpClient(handler)) { Uri = "https://test.local/" };

        await client.SignInUsingCredentialsAsync("admin", "password");
        Assert.NotNull(client.Session);

        await client.SignOut();
        Assert.Null(client.Session);

        handler.Requests.Clear();
        await client.SignInUsingCredentialsAsync("other", "password");

        var getApplication = Assert.Single(handler.Requests, r => r.Url.Contains("GetApplication"));
        Assert.Null(JObject.Parse(getApplication.Body)["session"]);
    }
}
