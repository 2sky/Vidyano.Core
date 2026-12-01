using System.Globalization;
using Vidyano.Script.Diagnostics;
using Vidyano.Script.Runtime;
using Xunit;

namespace Vidyano.Script.IntegrationTests;

/// <summary>
/// One .visc per verb family, each run against the REAL in-process Vidyano server — no
/// demo.vidyano.com, no database, no mocking. These are the regression tests the .visc engine could
/// never have in CI before (the old samples needed a live RavenDB at :44353). Data is re-seeded per
/// test (see the constructor); each script signs in fresh.
/// </summary>
[Collection(VidyanoAppCollection.Name)]
public sealed class VerbFamilyTests
{
    private readonly VidyanoAppFixture _app;

    public VerbFamilyTests(VidyanoAppFixture app)
    {
        _app = app;
        ShopContext.Reset();
    }

    private Task<ScriptResult> Run(string script, VidyanoScriptOptions? options = null)
    {
        options ??= new VidyanoScriptOptions();
        options.Backend = _app.Backend;
        return VidyanoScript.RunAsync(script, options);
    }

    private static void AssertOk(ScriptResult result) => Assert.True(result.Ok, result.Describe());

    /// <summary>Every diagnostic across every statement of the run — failures, skips, and warnings that
    /// rode on passing statements alike. Lets a test assert on a specific <see cref="ErrorKind"/> without
    /// re-walking the step/statement tree each time.</summary>
    private static IEnumerable<Diagnostic> AllDiagnostics(ScriptResult result) =>
        result.Steps.SelectMany(s => s.Statements).SelectMany(s => s.Diagnostics);

    [Fact]
    public async Task SignIn_Open_QueryCount()
    {
        // 4 products: Widget, Gadget, Gizmo, plus the "Faulty" load-fault fixture (ShopContext.UnloadableProductName).
        AssertOk(await Run("""
            SIGN-IN admin / admin
            OPEN MenuItem Home/Products
            EXPECT NavStack.Depth = 1
            EXPECT NavStack.Top.Kind = "Query"
            EXPECT NavStack.Top.Name = "Products"
            EXPECT TotalItems = 4
            """));
    }

    [Fact]
    public async Task OpenRow_GoBack_NavStack()
    {
        AssertOk(await Run("""
            SIGN-IN admin / admin
            OPEN MenuItem Home/Products
            OPEN-ROW WHERE Name = "Widget"
            EXPECT NavStack.Depth = 2
            EXPECT NavStack.Top.Kind = "PersistentObject"
            EXPECT NavStack.Top.Name = "Product"
            GO-BACK
            EXPECT NavStack.Depth = 1
            EXPECT NavStack.Top.Kind = "Query"
            """));
    }

    [Fact]
    public async Task Edit_Set_Save_Persists()
    {
        AssertOk(await Run("""
            SIGN-IN admin / admin
            OPEN MenuItem Home/Products
            OPEN-ROW WHERE Name = "Widget"
            EDIT
            EXPECT IsInEdit = true
            SET Color = "Purple"
            EXPECT Color = "Purple"
            SAVE
            EXPECT NavStack.Depth = 1
            SEARCH ""
            OPEN-ROW WHERE Name = "Widget"
            EXPECT Color = "Purple"
            """));
    }

    [Fact]
    public async Task Action_ReturnsNotification()
    {
        AssertOk(await Run("""
            SIGN-IN admin / admin
            OPEN MenuItem Home/Products
            OPEN-ROW WHERE Name = "Widget"
            ACTION HelloWorld
            EXPECT Notification.Type = "OK"
            EXPECT Notification MATCHES "Hello"
            """));
    }

    [Fact]
    public async Task Action_ReturnsErrorNotification_FailsLoudly()
    {
        // A custom action that signals failure by RETURNING a Notification(..., Error) — not setting it on the
        // PO and returning null — must surface as an ACTION failure: the web client shows it as a toast, so it
        // can't pass silently. Before the fix the returned Vidyano.Notification was dropped and ACTION reported
        // success.
        var result = await Run("""
            SIGN-IN admin / admin
            OPEN MenuItem Home/Products
            OPEN-ROW WHERE Name = "Widget"
            ACTION RejectWithNotification
            """);

        Assert.False(result.Ok, result.Describe());
        Assert.Contains(AllDiagnostics(result), d => d.Kind == ErrorKind.AssertNotificationError);
    }

    [Fact]
    public async Task Action_ReturnsErrorNotification_ExpectingError_ReadsNotification()
    {
        // EXPECTING ERROR absorbs the returned-notification failure (negative path), and the message is copied
        // onto the current PO so EXPECT Notification can read it — symmetric with the set-and-return-null and
        // server-throw paths.
        AssertOk(await Run("""
            SIGN-IN admin / admin
            OPEN MenuItem Home/Products
            OPEN-ROW WHERE Name = "Widget"
            ACTION RejectWithNotification EXPECTING ERROR
            EXPECT Notification.Type = "Error"
            EXPECT Notification MATCHES "not allowed"
            """));
    }

    [Fact]
    public async Task QueryAction_NoSelection_PostsEmptyArray_And_Opens()
    {
        // The Core fix: a query action invoked with NO selection posts an empty selectedItems array (not
        // null), so a server action that only needs an open query (EnsureQuery) runs and returns a PO to
        // open. With the old null payload EnsureQuery threw "DEV: Expected query and selected items" and no
        // PO came back. There is deliberately no SELECT-ROWS — selecting a row to satisfy the check was the
        // meaningless workaround this fix removes.
        AssertOk(await Run("""
            SIGN-IN admin / admin
            OPEN MenuItem Home/Products
            ACTION ImportProducts
            EXPECT NavStack.Depth = 2
            EXPECT NavStack.Top.Kind = "PersistentObject"
            EXPECT NavStack.Top.Name = "Product"
            """));
    }

    [Fact]
    public async Task QueryAction_ServerError_FailsLoudly()
    {
        // A query action that errors server-side sets the error on the Query (there's no PO). The ACTION verb
        // must surface that as a failure — regression for VidyanoSession only checking CurrentPo, which let a
        // failed query action pass silently.
        var result = await Run("""
            SIGN-IN admin / admin
            OPEN MenuItem Home/Products
            ACTION FailOnServer
            """);

        Assert.False(result.Ok, result.Describe());
        Assert.Contains(AllDiagnostics(result), d => d.Kind == ErrorKind.AssertNotificationError);
    }

    [Fact]
    public async Task QueryAction_ServerError_ExpectingError_ReadsQueryNotification()
    {
        // EXPECTING ERROR absorbs the query-action failure (negative path), leaving the error notification on
        // the Query — and EXPECT Notification now reads the current Query, not just a PO.
        AssertOk(await Run("""
            SIGN-IN admin / admin
            OPEN MenuItem Home/Products
            ACTION FailOnServer EXPECTING ERROR
            EXPECT Notification.Type = "Error"
            """));
    }

    [Fact]
    public async Task Search_ServerError_FailsLoudly()
    {
        // A text search the server rejects lands as an Error notification on the searched Query (Core catches the
        // failed ExecuteQuery). SEARCH must surface it — regression for the verb passing silently, which left the
        // stale rows in place for a later EXPECT TotalItems to trip over.
        var result = await Run($"""
            SIGN-IN admin / admin
            OPEN MenuItem Home/Products
            SEARCH {ShopContext.UnsearchableText}
            """);

        Assert.False(result.Ok, result.Describe());
        Assert.Contains(AllDiagnostics(result),
            d => d.Kind == ErrorKind.AssertNotificationError && d.Message.Contains("is not supported"));
    }

    [Fact]
    public async Task SearchDetail_ServerError_FailsLoudly()
    {
        var result = await Run($"""
            SIGN-IN admin / admin
            OPEN MenuItem Home/ProductCategories
            OPEN-ROW WHERE Name = "Tools"
            SEARCH Detail "ProductCategory_Products" {ShopContext.UnsearchableText}
            """);

        Assert.False(result.Ok, result.Describe());
        Assert.Contains(AllDiagnostics(result),
            d => d.Kind == ErrorKind.AssertNotificationError && d.Message.Contains("is not supported"));
    }

    [Fact]
    public async Task Search_ServerError_ExpectingError_ReadsQueryNotification()
    {
        AssertOk(await Run($"""
            SIGN-IN admin / admin
            OPEN MenuItem Home/Products
            SEARCH {ShopContext.UnsearchableText} EXPECTING ERROR
            EXPECT Notification.Type = "Error"
            EXPECT Notification MATCHES "is not supported"
            """));
    }

    [Fact]
    public async Task Search_ExpectingError_ButSucceeds_Fails()
    {
        var result = await Run("""
            SIGN-IN admin / admin
            OPEN MenuItem Home/Products
            SEARCH "" EXPECTING ERROR
            """);

        Assert.False(result.Ok, result.Describe());
        Assert.Contains(AllDiagnostics(result), d => d.Kind == ErrorKind.AssertExpectedError);
    }

    [Fact]
    public async Task Search_Success_ClearsStaleQueryError()
    {
        // A successful search resets the query's notification (as the web client's setResult does), so an error
        // left by an earlier verb neither fails this SEARCH nor lingers for EXPECT Notification.
        AssertOk(await Run("""
            SIGN-IN admin / admin
            OPEN MenuItem Home/Products
            ACTION FailOnServer EXPECTING ERROR
            EXPECT Notification.Type = "Error"
            SEARCH ""
            EXPECT Notification IS NULL
            EXPECT TotalItems = 4
            """));
    }

    [Fact]
    public async Task OpenRow_LoadError_ExpectingError_ReadsQueryNotification()
    {
        // The row-open analog of QueryAction_ServerError_ExpectingError: opening the "Faulty" row faults its
        // PO load server-side (OnLoad ends in an Error → HasError → the service throws). EXPECTING ERROR
        // absorbs the refused load, and — because the C# client now sets the error on the calling query
        // (QueryResultItem.Load → Query.SetNotification, mirroring the web client) rather than only throwing —
        // the notification stays on the still-current Products query for EXPECT Notification to read. No PO
        // frame is pushed (Depth stays 1). Before the fix the error lived only in the run diagnostic.
        AssertOk(await Run("""
            SIGN-IN admin / admin
            OPEN MenuItem Home/Products
            OPEN-ROW WHERE Name = "Faulty" EXPECTING ERROR
            EXPECT NavStack.Depth = 1
            EXPECT NavStack.Top.Kind = "Query"
            EXPECT Notification.Type = "Error"
            EXPECT Notification MATCHES "cannot be loaded"
            """));
    }

    [Fact]
    public async Task OpenRow_ExpectingError_OnSuccess_Fails()
    {
        // Inverse guard: EXPECTING ERROR on a row that DOES load must fail — the asserted negative path never
        // fired. Mirrors OpenPo_ExpectingError_OnSuccess_Fails.
        var result = await Run("""
            SIGN-IN admin / admin
            OPEN MenuItem Home/Products
            OPEN-ROW WHERE Name = "Widget" EXPECTING ERROR
            """);

        Assert.False(result.Ok, result.Describe());
        Assert.Contains(AllDiagnostics(result), d => d.Kind == ErrorKind.AssertExpectedError);
    }

    [Fact]
    public async Task OpenRow_ExpectingError_DoesNotAbsorbBadSelection()
    {
        // EXPECTING ERROR only absorbs a server-refused load, never a client-side selection failure: a WHERE
        // matching no row is an AssertFailed (authoring fault), outside the {server-error} set, so it stays
        // loud — never silently swallowed.
        var result = await Run("""
            SIGN-IN admin / admin
            OPEN MenuItem Home/Products
            OPEN-ROW WHERE Name = "Nonexistent" EXPECTING ERROR
            """);

        Assert.False(result.Ok, result.Describe());
        Assert.Contains(AllDiagnostics(result), d => d.Kind == ErrorKind.AssertFailed);
    }

    [Fact]
    public async Task Save_ExpectingError_OnSentinel()
    {
        AssertOk(await Run("""
            SIGN-IN admin / admin
            OPEN MenuItem Home/Products
            OPEN-ROW WHERE Name = "Gadget"
            EDIT
            SET Color = "Forbidden"
            SAVE EXPECTING ERROR
            EXPECT Notification.Type = "Error"
            EXPECT Notification MATCHES "not allowed"
            """));
    }

    [Fact]
    public async Task OpenPo_ByType_PushesFrame()
    {
        // Positive control for the point-load path EXPECTING ERROR asserts the negative of: a real id opens.
        AssertOk(await Run("""
            SIGN-IN admin / admin
            OPEN PersistentObject "Product" "1"
            EXPECT NavStack.Depth = 1
            EXPECT NavStack.Top.Kind = "PersistentObject"
            EXPECT NavStack.Top.Name = "Product"
            """));
    }

    [Fact]
    public async Task OpenPo_MissingId_ExpectingError_Passes()
    {
        // Negative path: a refused point-load (not-found) surfaces as a ServerError; EXPECTING ERROR
        // inverts it to a pass. No frame is pushed, so a following EXPECT can't read the PO.
        AssertOk(await Run("""
            SIGN-IN admin / admin
            OPEN PersistentObject "Product" "999" EXPECTING ERROR
            EXPECT NavStack.Depth = 0
            """));
    }

    [Fact]
    public async Task OpenPo_Refused_ExpectingError_ReadsRefusalNotification()
    {
        // The "Faulty" product's load ends in an Error (ProductActions.OnLoad), so the point-open by id is refused.
        // No frame is pushed, but the refusal message is what EXPECT Notification reads next — the error a browser
        // shows for a record it can't open.
        AssertOk(await Run("""
            SIGN-IN admin / admin
            OPEN PersistentObject "Product" "4" EXPECTING ERROR
            EXPECT NavStack.Depth = 0
            EXPECT Notification.Type = "Error"
            EXPECT Notification CONTAINS "cannot be loaded"
            """));
    }

    [Fact]
    public async Task OpenPo_Refusal_WinsOverTheCurrentFrame_UntilTheNextVerb()
    {
        AssertOk(await Run("""
            SIGN-IN admin / admin
            OPEN MenuItem Home/Products
            OPEN-ROW WHERE Name = "Widget"
            OPEN PersistentObject "Product" "4" EXPECTING ERROR
            EXPECT NavStack.Top.Name = "Product"
            EXPECT PO.ObjectId = "1"
            EXPECT Notification CONTAINS "cannot be loaded"
            GO-BACK
            EXPECT Notification IS NULL
            """));
    }

    [Fact]
    public async Task OpenQuery_Refused_ExpectingError_ReadsRefusalNotification()
    {
        AssertOk(await Run("""
            SIGN-IN admin / admin
            OPEN Query "NoSuchQuery" EXPECTING ERROR
            EXPECT Notification.Type = "Error"
            EXPECT Notification IS NOT NULL
            """));
    }

    [Fact]
    public async Task OpenPo_ExistingId_ExpectingError_Fails()
    {
        // Inverse guard: EXPECTING ERROR on an id that DOES open must fail (the asserted negative path
        // never fired) — proving the assertion is real, not a no-op.
        var result = await Run("""
            SIGN-IN admin / admin
            OPEN PersistentObject "Product" "1" EXPECTING ERROR
            """);

        Assert.False(result.Ok, result.Describe());
        Assert.Contains(AllDiagnostics(result), d => d.Kind == ErrorKind.AssertExpectedError);
    }

    [Fact]
    public async Task OpenQuery_ByName_PushesFrame()
    {
        AssertOk(await Run("""
            SIGN-IN admin / admin
            OPEN Query "Products"
            EXPECT NavStack.Depth = 1
            EXPECT NavStack.Top.Kind = "Query"
            """));
    }

    [Fact]
    public async Task OpenQuery_Missing_ExpectingError_Passes()
    {
        // A refused query-load surfaces as a ServerError ("Unable to find query"); EXPECTING ERROR
        // inverts it to a pass and pushes no frame.
        AssertOk(await Run("""
            SIGN-IN admin / admin
            OPEN Query "NoSuchQuery" EXPECTING ERROR
            EXPECT NavStack.Depth = 0
            """));
    }

    [Fact]
    public async Task OpenQuery_Existing_ExpectingError_Fails()
    {
        var result = await Run("""
            SIGN-IN admin / admin
            OPEN Query "Products" EXPECTING ERROR
            """);

        Assert.False(result.Ok, result.Describe());
        Assert.Contains(AllDiagnostics(result), d => d.Kind == ErrorKind.AssertExpectedError);
    }

    [Fact]
    public async Task OpenMenuItem_Missing_ExpectingError_Passes()
    {
        // A menu path that doesn't resolve for this user surfaces as ResolveMenuItem (a client-side menu
        // walk); EXPECTING ERROR absorbs it — the "this menu entry should not be reachable" assertion.
        AssertOk(await Run("""
            SIGN-IN admin / admin
            OPEN MenuItem "NoSuchUnit" EXPECTING ERROR
            EXPECT NavStack.Depth = 0
            """));
    }

    [Fact]
    public async Task OpenMenuItem_Existing_ExpectingError_Fails()
    {
        var result = await Run("""
            SIGN-IN admin / admin
            OPEN MenuItem Home/Products EXPECTING ERROR
            """);

        Assert.False(result.Ok, result.Describe());
        Assert.Contains(AllDiagnostics(result), d => d.Kind == ErrorKind.AssertExpectedError);
    }

    [Fact]
    public async Task TriggersRefresh_OnRefresh_UpdatesOtherAttribute()
    {
        // Setting Product.Trigger (marked TriggersRefresh) round-trips through ProductActions.OnRefresh,
        // which mirrors it into the unrelated Product.Echo. Regression for the client refresh path:
        // SET -> SetValueAsync -> RefreshAttributesAsync, with the server-modified Echo flowing back so
        // EXPECT sees a value the SET itself never wrote.
        AssertOk(await Run("""
            SIGN-IN admin / admin
            OPEN MenuItem Home/Products
            OPEN-ROW WHERE Name = "Widget"
            EDIT
            SET Trigger = "Purple"
            EXPECT Echo = "echo:Purple"
            """));
    }

    [Fact]
    public async Task Follow_Reference_OpensTarget()
    {
        AssertOk(await Run("""
            SIGN-IN admin / admin
            OPEN MenuItem Home/Products
            OPEN-ROW WHERE Name = "Widget"
            FOLLOW Category
            EXPECT NavStack.Top.Kind = "PersistentObject"
            EXPECT NavStack.Top.Name = "ProductCategory"
            """));
    }

    [Fact]
    public async Task DetailQuery_LoadsChildRows()
    {
        AssertOk(await Run("""
            SIGN-IN admin / admin
            OPEN MenuItem Home/ProductCategories
            OPEN-ROW WHERE Name = "Tools"
            SEARCH Detail "ProductCategory_Products"
            EXPECT Detail "ProductCategory_Products" TotalItems = 2
            """));
    }

    [Fact]
    public async Task SetFile_AttachesToBinaryFileAttribute()
    {
        var dir = Path.Combine(Path.GetTempPath(), "visc-it-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        await File.WriteAllTextAsync(Path.Combine(dir, "payload.txt"), "hello from a file");
        try
        {
            AssertOk(await Run("""
                SIGN-IN admin / admin
                OPEN MenuItem Home/Documents
                OPEN-ROW WHERE Name = "Spec"
                EDIT
                SET File = FILE "payload.txt"
                SAVE
                """, new VidyanoScriptOptions { FileRoot = dir }));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task TranslatedString_SetAndExpect_PerLanguage_RoundTrips()
    {
        // Product.Title is a TranslatedString ({"en":…,"nl":…,"de":…}). Pin the session language so the
        // bare SET/EXPECT (current-language) path is deterministic, set the current language and ONE other
        // (nl), leave de untouched, save, reopen, and assert: the current-language value persisted, the
        // explicit nl write persisted, and the untouched de keeps its seed (the client merge preserves it).
        AssertOk(await Run("""
            SIGN-IN admin / admin LANGUAGE en
            OPEN MenuItem Home/Products
            OPEN-ROW WHERE Name = "Widget"
            EXPECT Title = "Widget"                  ## current-language (en) seed via Value
            EXPECT Title LANGUAGE nl = "Hulpmiddel"  ## seeded Dutch translation
            EDIT
            SET Title = "Widget-en"                  ## current language (en)
            SET Title LANGUAGE nl = "Hulpmiddel-2"   ## a specific language
            EXPECT Title LANGUAGE nl = "Hulpmiddel-2"
            SAVE
            SEARCH ""
            OPEN-ROW WHERE Name = "Widget"
            EXPECT Title = "Widget-en"               ## current language persisted
            EXPECT Title LANGUAGE en = "Widget-en"   ## same, addressed explicitly
            EXPECT Title LANGUAGE nl = "Hulpmiddel-2"
            EXPECT Title LANGUAGE de = "Werkzeug"    ## untouched language preserved through the merge
            """));
    }

    [Fact]
    public async Task TranslatedString_Language_OnNonTranslatedAttribute_Fails()
    {
        // LANGUAGE only applies to a TranslatedString — Color is a plain String, so the SET fails loudly
        // rather than silently dropping the clause.
        var result = await Run("""
            SIGN-IN admin / admin
            OPEN MenuItem Home/Products
            OPEN-ROW WHERE Name = "Widget"
            EDIT
            SET Color LANGUAGE nl = "Blauw"
            """);

        Assert.False(result.Ok, result.Describe());
        Assert.Contains(AllDiagnostics(result), d => d.Kind == ErrorKind.ParseUnexpectedToken && d.Message.Contains("LANGUAGE"));
    }

    [Fact]
    public async Task TranslatedString_SetValueAsync_PersistsThroughOptions()
    {
        // The .visc SET path routes a TranslatedString through SetCurrentTranslationAsync, so only a direct
        // Core test covers the standard value channel (SetValueAsync -> UpdateValue) a UI binding uses. That
        // channel MUST write the translation map (OptionsDirect[0], the server's save channel), not just
        // Value — otherwise the save sends a stale map and the edit is silently lost (Gemini, PR #42). With
        // the bug, the reloaded current-language Value would still read the seed; with the fix it round-trips.
        var conn = await _app.Backend.StartAsync();
        var client = new Client(conn.HttpClient) { Uri = conn.BaseUri };
        await client.SignInUsingCredentialsAsync("admin", "admin");

        var po = await client.GetPersistentObjectAsync("Product", "1"); // Widget: en=Widget, nl=Hulpmiddel, de=Werkzeug
        po.Edit();
        await po["Title"].SetValueAsync("Widget-via-value");            // the normal value channel
        await po.Save();

        var reloaded = await client.GetPersistentObjectAsync("Product", "1");
        var title = reloaded["Title"];

        // (a) the current-language edit persisted — fails if UpdateValue wrote only Value (stale Options[0]).
        Assert.Equal("Widget-via-value", (string)title.Value);

        // (b) the untouched languages survived — proof the whole map round-tripped through Options[0], not
        //     just the one Value slot. Two of the three distinct seed values must remain.
        var all = (TranslatedString)title;
        Assert.NotNull(all);
        var seedSurvivors = new[] { "Widget", "Hulpmiddel", "Werkzeug" }
            .Count(seed => all!.Languages.Any(lang => all[lang] == seed));
        Assert.Equal(2, seedSurvivors);
    }

    [Fact]
    public async Task OptionsDirect_PublicSetter_ReachesServerOnSave()
    {
        // Some attribute types (e.g. a custom file upload) carry client-written data in Options that the server reads on
        // save; tests drive that the way the web component does: set the value, then the raw options. A
        // TranslatedString reads its map from Options[0] on save, so it proves the raw options round-trip.
        var conn = await _app.Backend.StartAsync();
        var client = new Client(conn.HttpClient) { Uri = conn.BaseUri };
        await client.SignInUsingCredentialsAsync("admin", "admin");

        var po = await client.GetPersistentObjectAsync("Product", "1");
        po.Edit();
        var title = po["Title"];
        await title.SetValueAsync("Widget-via-options");
        var options = title.OptionsDirect.ToArray();
        options[0] = """{"en":"Widget-via-options","nl":"Via opties","de":"Werkzeug"}""";
        title.OptionsDirect = options;
        await po.Save();

        var reloaded = (TranslatedString)(await client.GetPersistentObjectAsync("Product", "1"))["Title"];
        Assert.Equal("Via opties", reloaded!["nl"]);
    }

    [Fact]
    public async Task DateOnly_TimeOnly_ReadRoundTrips()
    {
        // The server maps a DateOnly property to a Date attribute (wire "dd-MM-yyyy", no time) and a TimeOnly
        // property to a Time attribute (wire "HH:mm"). The client modelled both as the full DateTime/TimeSpan
        // forms and parsed only those, so a read silently defaulted (Date -> today/null, Time -> zero/null).
        // This pins the corrected read path against real server output.
        var conn = await _app.Backend.StartAsync();
        var client = new Client(conn.HttpClient) { Uri = conn.BaseUri };
        await client.SignInUsingCredentialsAsync("admin", "admin");

        var po = await client.GetPersistentObjectAsync("Product", "1"); // Widget: 15-03-2024, 14:30
        Assert.Equal(new DateTime(2024, 3, 15), (DateTime)po["ReleaseDate"].Value);
        Assert.Equal(new TimeSpan(14, 30, 0), (TimeSpan)po["ReleaseTime"].Value);
    }

    [Fact]
    public async Task DateOnly_SaveRoundTrips()
    {
        // The Date write path: the client sends its midnight DateTime as "dd-MM-yyyy HH:mm:ss.FFFFFFF" and the
        // server's DateOnly parse takes the date part — so an edited date persists and reads back correctly.
        var conn = await _app.Backend.StartAsync();
        var client = new Client(conn.HttpClient) { Uri = conn.BaseUri };
        await client.SignInUsingCredentialsAsync("admin", "admin");

        var po = await client.GetPersistentObjectAsync("Product", "1");
        po.Edit();
        await po["ReleaseDate"].SetValueAsync(new DateTime(2030, 12, 25));
        await po.Save();

        var reloaded = await client.GetPersistentObjectAsync("Product", "1");
        Assert.Equal(new DateTime(2030, 12, 25), (DateTime)reloaded["ReleaseDate"].Value);
    }

    [Fact]
    public async Task Expect_TemporalAttributes_CompareByValue_IndependentOfCulture()
    {
        // attr.Value of a date/time attribute is a typed DateTime/TimeSpan; EXPECT must compare it BY VALUE
        // against the literal's invariant service-string form (what SET writes), not via attr.Value.ToString()
        // under the ambient thread culture. Pinning a non-matching locale (en-US: "3/15/2024 12:00:00 AM")
        // proves the comparison no longer depends on the host machine's locale. Widget: 15-03-2024, 14:30.
        var original = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("en-US");

            AssertOk(await Run("""
                SIGN-IN admin / admin
                OPEN MenuItem Home/Products
                OPEN-ROW WHERE Name = "Widget"
                EXPECT ReleaseDate = "15-03-2024"
                EXPECT ReleaseDate != "20-01-2025"
                EXPECT ReleaseDate < "01-01-2025"
                EXPECT ReleaseDate > "01-01-2024"
                EXPECT ReleaseTime = "14:30"
                """));

            // A non-matching date must make EXPECT fail — by-value comparison, not a silent default match.
            var mismatch = await Run("""
                SIGN-IN admin / admin
                OPEN MenuItem Home/Products
                OPEN-ROW WHERE Name = "Widget"
                EXPECT ReleaseDate = "01-01-2000"
                """);
            Assert.False(mismatch.Ok, mismatch.Describe());
        }
        finally
        {
            CultureInfo.CurrentCulture = original;
        }
    }

    [Fact]
    public async Task Confirm_AnswersRetryDialog()
    {
        AssertOk(await Run("""
            SIGN-IN admin / admin
            OPEN MenuItem Home/Products
            OPEN-ROW WHERE Name = "Widget"
            ACTION AskFirst
            EXPECT NavStack.Top.Kind = "RetryDialog"
            EXPECT RetryDialog.Title = "Are you sure?"
            CONFIRM "Yes"
            EXPECT Notification.Type = "OK"
            EXPECT Notification MATCHES "Yes"
            """));
    }

    [Fact]
    public async Task Confirm_ExpectingError_AbsorbsResumeFailure()
    {
        // The "No" option throws server-side; the resumed action fails with an error notification. EXPECTING
        // ERROR asserts that negative path, and the notification stays readable on the current PO afterward.
        AssertOk(await Run("""
            SIGN-IN admin / admin
            OPEN MenuItem Home/Products
            OPEN-ROW WHERE Name = "Widget"
            ACTION AskFirst
            EXPECT NavStack.Top.Kind = "RetryDialog"
            CONFIRM "No" EXPECTING ERROR
            EXPECT Notification.Type = "Error"
            EXPECT Notification MATCHES "Cancelled"
            """));
    }

    [Fact]
    public async Task Confirm_BareOnResumeFailure_FailsLoudly()
    {
        // Without EXPECTING ERROR, a resume that errors server-side is a genuine failure — the negative path
        // must not pass silently. Pins that CONFIRM surfaces the resumed action's error notification.
        var result = await Run("""
            SIGN-IN admin / admin
            OPEN MenuItem Home/Products
            OPEN-ROW WHERE Name = "Widget"
            ACTION AskFirst
            CONFIRM "No"
            """);

        Assert.False(result.Ok, result.Describe());
        Assert.Contains(AllDiagnostics(result), d => d.Kind == ErrorKind.AssertNotificationError);
    }

    [Fact]
    public async Task Confirm_ExpectingError_OnSuccess_Fails()
    {
        // Inverse guard: EXPECTING ERROR on a resume that SUCCEEDS must fail — the asserted negative path never
        // fired. Mirrors the other verbs' EXPECTING-ERROR-on-success guards.
        var result = await Run("""
            SIGN-IN admin / admin
            OPEN MenuItem Home/Products
            OPEN-ROW WHERE Name = "Widget"
            ACTION AskFirst
            CONFIRM "Yes" EXPECTING ERROR
            """);

        Assert.False(result.Ok, result.Describe());
        Assert.Contains(AllDiagnostics(result), d => d.Kind == ErrorKind.AssertExpectedError);
    }

    // --- ADD-REFERENCE (custom AddReference picker round-trip) -----------------------------------
    //
    // LinkProducts is a PO-level action on ProductCategory that returns AddReference("Products"); the .visc
    // ACTION opens the picker as a modal frame, ADD-REFERENCE confirms it, and ProductActions.OnAddReference
    // re-homes the picked products into the category. "Tools" seeds with 2 products (Widget, Gizmo); "Gadget"
    // starts in "Electronics", so linking it makes Tools hold 3.

    [Fact]
    public async Task AddReference_InlineSelector_LinksRowAndReachesOnAddReference()
    {
        AssertOk(await Run("""
            SIGN-IN admin / admin
            OPEN MenuItem Home/ProductCategories
            OPEN-ROW WHERE Name = "Tools"
            ACTION LinkProducts
            EXPECT NavStack.Depth = 3
            EXPECT NavStack.Top.Kind = "AddReferenceDialog"
            ADD-REFERENCE WHERE Name = "Gadget"
            EXPECT NavStack.Depth = 2
            EXPECT NavStack.Top.Kind = "PersistentObject"
            EXPECT NavStack.Top.Name = "ProductCategory"
            SEARCH Detail "ProductCategory_Products"
            EXPECT Detail "ProductCategory_Products" TotalItems = 3
            """));
    }

    [Fact]
    public async Task AddReference_ExplicitSelect_ThenBareConfirm_Links()
    {
        // The full picker workflow: load the picker, assert its contents, SELECT-ROWS on it, then bare
        // ADD-REFERENCE confirms the current selection.
        AssertOk(await Run("""
            SIGN-IN admin / admin
            OPEN MenuItem Home/ProductCategories
            OPEN-ROW WHERE Name = "Tools"
            ACTION LinkProducts
            SEARCH ""
            EXPECT TotalItems = 4
            SELECT-ROWS WHERE Name = "Gadget"
            EXPECT Selection.Count = 1
            ADD-REFERENCE
            EXPECT NavStack.Top.Kind = "PersistentObject"
            SEARCH Detail "ProductCategory_Products"
            EXPECT Detail "ProductCategory_Products" TotalItems = 3
            """));
    }

    [Fact]
    public async Task AddReference_NoSelection_FailsLoudly()
    {
        // Confirming with nothing selected is always an authoring mistake — fail rather than silently no-op.
        var result = await Run("""
            SIGN-IN admin / admin
            OPEN MenuItem Home/ProductCategories
            OPEN-ROW WHERE Name = "Tools"
            ACTION LinkProducts
            ADD-REFERENCE
            """);

        Assert.False(result.Ok, result.Describe());
        Assert.Contains(AllDiagnostics(result), d => d.Kind == ErrorKind.AssertFailed);
    }

    [Fact]
    public async Task AddReference_PickerOpen_GatesNonPickerVerbs()
    {
        // While the picker is open the script is frozen to the picker verbs; an OPEN would bury it, so it
        // trips state-add-reference-pending.
        var result = await Run("""
            SIGN-IN admin / admin
            OPEN MenuItem Home/ProductCategories
            OPEN-ROW WHERE Name = "Tools"
            ACTION LinkProducts
            OPEN MenuItem Home/Products
            """);

        Assert.False(result.Ok, result.Describe());
        Assert.Contains(AllDiagnostics(result), d => d.Kind == ErrorKind.StateAddReferencePending);
    }

    [Fact]
    public async Task AddReference_GoBack_DismissesPickerWithoutLinking()
    {
        // GO-BACK dismisses the picker; the category's products are unchanged (still the 2 seeds).
        AssertOk(await Run("""
            SIGN-IN admin / admin
            OPEN MenuItem Home/ProductCategories
            OPEN-ROW WHERE Name = "Tools"
            ACTION LinkProducts
            EXPECT NavStack.Top.Kind = "AddReferenceDialog"
            GO-BACK
            EXPECT NavStack.Top.Kind = "PersistentObject"
            EXPECT NavStack.Top.Name = "ProductCategory"
            SEARCH Detail "ProductCategory_Products"
            EXPECT Detail "ProductCategory_Products" TotalItems = 2
            """));
    }

    // --- built-in AddReference of a detail query ---------------------------------------------------
    //
    // ProductCategory_Members has a lookup source (ProductCategory_Candidates: products outside the category), so
    // the server offers its built-in AddReference. Like the web client, ACTION opens a lookup clone of the detail
    // query as the picker; ADD-REFERENCE posts Query.AddReference against the DETAIL query, without AddAction —
    // ProductActions.OnAddReference re-homes the picked product.

    [Fact]
    public async Task BuiltInAddReference_PickerListsLookupSource_AndConfirmLinks()
    {
        AssertOk(await Run("""
            SIGN-IN admin / admin
            OPEN MenuItem Home/ProductCategories
            OPEN-ROW WHERE Name = "Tools"
            SEARCH Detail "ProductCategory_Members"
            EXPECT Detail "ProductCategory_Members" TotalItems = 2
            ACTION Detail "ProductCategory_Members" AddReference
            EXPECT NavStack.Depth = 3
            EXPECT NavStack.Top.Kind = "AddReferenceDialog"
            EXPECT NavStack.Top.Name = "ProductCategory_Members"
            EXPECT TotalItems = 2
            ADD-REFERENCE WHERE Name = "Gadget"
            EXPECT NavStack.Depth = 2
            EXPECT NavStack.Top.Name = "ProductCategory"
            SEARCH Detail "ProductCategory_Members"
            EXPECT Detail "ProductCategory_Members" TotalItems = 3
            """));
    }

    [Fact]
    public async Task BuiltInAddReference_AndNew_AreSeparateVisibleActions()
    {
        // The detail offers both New and AddReference. Like the web client, they are two independent visible
        // actions: Core no longer folds them into one "AddReference" (New/Existing menu) that hid New.
        AssertOk(await Run("""
            SIGN-IN admin / admin
            OPEN MenuItem Home/ProductCategories
            OPEN-ROW WHERE Name = "Tools"
            EXPECT Detail "ProductCategory_Members" Action AddReference IS VISIBLE
            EXPECT Detail "ProductCategory_Members" Action New IS VISIBLE
            EXPECT Detail "ProductCategory_Members" Action New IS AVAILABLE
            ACTION Detail "ProductCategory_Members" New
            EXPECT NavStack.Top.Kind = "PersistentObject"
            EXPECT NavStack.Top.Name = "Product"
            EXPECT PO.IsNew = true
            """));
    }

    [Fact]
    public async Task BuiltInAddReference_RowNotInLookupSource_CannotBePicked()
    {
        // Widget is already in Tools, so the lookup (picker) doesn't list it — proving the picker ran asLookup
        // against the lookup source rather than re-listing the detail's own rows.
        var result = await Run("""
            SIGN-IN admin / admin
            OPEN MenuItem Home/ProductCategories
            OPEN-ROW WHERE Name = "Tools"
            ACTION Detail "ProductCategory_Members" AddReference
            ADD-REFERENCE WHERE Name = "Widget"
            """);

        Assert.False(result.Ok, result.Describe());
        Assert.Contains(AllDiagnostics(result), d => d.Kind == ErrorKind.AssertFailed);
    }

    [Fact]
    public async Task BuiltInAddReference_GoBack_DismissesWithoutLinking()
    {
        AssertOk(await Run("""
            SIGN-IN admin / admin
            OPEN MenuItem Home/ProductCategories
            OPEN-ROW WHERE Name = "Tools"
            ACTION Detail "ProductCategory_Members" AddReference
            SELECT-ROWS WHERE Name = "Gadget"
            GO-BACK
            SEARCH Detail "ProductCategory_Members"
            EXPECT Detail "ProductCategory_Members" TotalItems = 2
            """));
    }

    [Fact]
    public async Task AddReference_NoPickerOpen_FailsLoudly()
    {
        // ADD-REFERENCE with no picker open is a state error, mirroring CONFIRM with no retry.
        var result = await Run("""
            SIGN-IN admin / admin
            OPEN MenuItem Home/Products
            ADD-REFERENCE WHERE Name = "Gadget"
            """);

        Assert.False(result.Ok, result.Describe());
        Assert.Contains(AllDiagnostics(result), d => d.Kind == ErrorKind.StateNoAddReferencePending);
    }

    // --- hidden-attribute SET across guard modes -------------------------------------------------
    //
    // Product.Secret is hidden (ProductActions.OnLoad sets Visibility = Never), modelling a field only a
    // custom web component edits. Core itself never blocks setting a hidden-but-editable attribute
    // (PersistentObjectAttribute.UpdateValue gates on read-only alone), so these pin the .visc SET guard:
    // it tiers with reachability — navigation rejects, audit warns-but-allows, direct allows silently.

    [Fact]
    public async Task HiddenAttribute_NavigationMode_RejectsSet()
    {
        // Default mode. The standard UI would never surface Secret, so SET is rejected before it touches
        // the value — the regression that would have let this through is exactly the one the users hit.
        var result = await Run("""
            SIGN-IN admin / admin
            OPEN MenuItem Home/Products
            OPEN-ROW WHERE Name = "Widget"
            EDIT
            SET Secret = "classified"
            """);

        Assert.False(result.Ok, result.Describe());
        Assert.Contains(AllDiagnostics(result), d => d.Kind == ErrorKind.GuardAttributeHidden);
    }

    [Fact]
    public async Task HiddenAttribute_DirectMode_AllowsAndRoundTrips()
    {
        // @mode = direct is the documented escape hatch for the custom-component path: SET reaches the
        // hidden attribute, SAVE posts it, and reopening reads it back (the EXPECT read tiers the same way).
        AssertOk(await Run("""
            @mode = direct
            SIGN-IN admin / admin
            OPEN MenuItem Home/Products
            OPEN-ROW WHERE Name = "Widget"
            EDIT
            SET Secret = "classified"
            SAVE
            SEARCH ""
            OPEN-ROW WHERE Name = "Widget"
            EXPECT Secret = "classified"
            """));
    }

    [Fact]
    public async Task HiddenAttribute_AuditMode_WarnsButAllows()
    {
        // Audit tier: the set is allowed (so the round-trip persists like direct) but carries a non-failing
        // warning so a reviewer sees the custom-component path was exercised.
        var result = await Run("""
            @mode = audit
            SIGN-IN admin / admin
            OPEN MenuItem Home/Products
            OPEN-ROW WHERE Name = "Widget"
            EDIT
            SET Secret = "classified"
            SAVE
            SEARCH ""
            OPEN-ROW WHERE Name = "Widget"
            EXPECT Secret = "classified"
            """);

        AssertOk(result);
        // The warning rides on the (passing) SET — same kind as the navigation failure, but the run is ok.
        Assert.Contains(AllDiagnostics(result), d => d.Kind == ErrorKind.GuardAttributeHidden);
    }

    [Fact]
    public async Task ReadOnlyAttribute_DirectMode_StillRejected()
    {
        // Read-only is the hard guard the mode tier never relaxes: a read-only attribute is genuinely not
        // settable (even by a custom component), so direct — the most permissive mode — still rejects it.
        // This pins that the hidden-attribute escape hatch did not also widen the read-only guard.
        var result = await Run("""
            @mode = direct
            SIGN-IN admin / admin
            OPEN MenuItem Home/Products
            OPEN-ROW WHERE Name = "Widget"
            EDIT
            SET Locked = "tampered"
            """);

        Assert.False(result.Ok, result.Describe());
        Assert.Contains(AllDiagnostics(result), d => d.Kind == ErrorKind.GuardAttributeReadOnly);
    }

    [Fact]
    public async Task NamedSessions_AreIsolated()
    {
        // Two named identities over the SAME in-process server, each with its own cookie jar (minted via
        // the adapter's MintIsolatedAsync). Proves named sessions reach the in-memory TestServer at all —
        // the old mintFresh hard-built a socket client a TestServer can't answer — and that their nav
        // state is independent: @b is freshly signed in (empty stack) while @a keeps its open Query.
        AssertOk(await Run("""
            SIGN-IN @a = admin / admin
            OPEN MenuItem Home/Products
            EXPECT NavStack.Depth = 1
            EXPECT NavStack.Top.Name = "Products"
            SIGN-IN @b = admin / admin
            EXPECT NavStack.Depth = 0
            OPEN MenuItem Home/ProductCategories
            EXPECT NavStack.Top.Name = "ProductCategories"
            USE @a
            EXPECT NavStack.Depth = 1
            EXPECT NavStack.Top.Name = "Products"
            """));
    }
}
