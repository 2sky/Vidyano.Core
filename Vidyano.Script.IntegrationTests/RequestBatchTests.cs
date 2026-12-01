using Newtonsoft.Json.Linq;
using Vidyano.ViewModel;
using Xunit;

namespace Vidyano.Script.IntegrationTests;

/// <summary>
/// Core's <see cref="RequestBatch"/> (<c>Client.CreateBatch</c>) against the REAL in-process server's
/// <c>ExecuteBatch</c>: steps chained through their handles run as one request, a failed step doesn't stop the
/// batch, and the client-side guards fire before anything is sent.
/// </summary>
[Collection(VidyanoAppCollection.Name)]
public sealed class RequestBatchTests
{
    private readonly VidyanoAppFixture _app;

    public RequestBatchTests(VidyanoAppFixture app)
    {
        _app = app;
        ShopContext.Reset();
    }

    private async Task<(Client Client, List<string> Posts)> SignInAsync()
    {
        var conn = await _app.Backend.StartAsync();
        var client = new Client(conn.HttpClient) { Uri = conn.BaseUri };
        await client.SignInUsingCredentialsAsync("admin", "admin");

        var posts = new List<string>();
        client.LogPosts = (method, _) => posts.Add(method);

        return (client, posts);
    }

    [Fact]
    public async Task ChainedSteps_RunAsOneRequest()
    {
        var (client, posts) = await SignInAsync();

        var batch = client.CreateBatch();
        var widget = batch.GetPersistentObject("Product", "1");
        var hello = batch.ExecuteAction("PersistentObject.HelloWorld", parent: widget); // the server feeds widget's result in
        var products = batch.GetQuery("Products");
        var rows = batch.ExecuteQuery(products);
        await batch.ExecuteAsync();

        Assert.Equal(["ExecuteBatch"], posts);

        Assert.Equal("1", widget.Result.ObjectId);
        Assert.Null(widget.Notification);

        Assert.Equal("1", hello.Result.ObjectId);
        Assert.Equal("Hello, World!", hello.Notification);
        Assert.Equal(NotificationType.OK, hello.NotificationType);

        Assert.Equal("Products", products.Result.Name);
        Assert.Equal(ShopContext.AllProducts.Count, ((JArray)rows.Result["items"]!).Count);
    }

    [Fact]
    public async Task ClientValues_AreSentAsIs()
    {
        var (client, _) = await SignInAsync();
        var widget = await client.GetPersistentObjectAsync("Product", "1");

        var batch = client.CreateBatch();
        var hello = batch.ExecuteAction("PersistentObject.HelloWorld", parent: widget);
        await batch.ExecuteAsync();

        Assert.Equal("Hello, World!", hello.Result.Notification);
    }

    [Fact]
    public async Task FailedStep_DoesNotStopTheBatch()
    {
        var (client, _) = await SignInAsync();

        var batch = client.CreateBatch();
        var missing = batch.GetPersistentObject("DoesNotExist", "1");
        var dependent = batch.ExecuteAction("PersistentObject.HelloWorld", parent: missing);
        var products = batch.GetQuery("Products");
        await batch.ExecuteAsync();

        Assert.Null(missing.Result);
        Assert.NotNull(missing.Notification);
        Assert.Equal(NotificationType.Error, missing.NotificationType);

        Assert.Null(dependent.Result);
        Assert.NotNull(dependent.Notification);

        Assert.Equal("Products", products.Result.Name);
    }

    [Fact]
    public async Task Guards_FireBeforeAnythingIsSent()
    {
        var (client, posts) = await SignInAsync();

        var batch = client.CreateBatch();
        var widget = batch.GetPersistentObject("Product", "1");
        Assert.Throws<InvalidOperationException>(() => widget.Result);

        var other = client.CreateBatch();
        Assert.Throws<ArgumentException>(() => other.ExecuteAction("PersistentObject.HelloWorld", parent: widget));
        Assert.Throws<ArgumentNullException>(() => other.ExecuteAction("PersistentObject.HelloWorld"));

        await other.ExecuteAsync(); // empty: nothing to send
        Assert.Empty(posts);

        await batch.ExecuteAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(batch.ExecuteAsync);
        Assert.Throws<InvalidOperationException>(() => batch.GetQuery("Products"));
    }
}
