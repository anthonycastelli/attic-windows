using Attic.Core.Sync;

namespace Attic.Core.Tests;

public sealed class SyncEngineTests : IDisposable
{
    private const string Copy = "Notes (PC conflicted copy).txt";

    private readonly FakeServer server = new();
    private readonly FakeTree tree;
    private readonly FakeObserver observer = new();
    private readonly ItemDatabase database = new(":memory:");
    private readonly SyncEngine engine;

    public SyncEngineTests()
    {
        tree = new FakeTree(server);
        engine = new SyncEngine(server, tree, database, FakeServer.Root, "PC", observer);
    }

    public void Dispose() => database.Dispose();

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;
    private Task Pull() => engine.PullAsync(Cancel);
    private Task<IReadOnlyList<string>> Push(params string[] paths) => engine.PushAsync(paths, Cancel);

    [Fact]
    public async Task FirstPullListsEverythingOnlineOnly()
    {
        var folder = server.AddFolder("Photos");
        server.AddFile("Lake.jpg", "lake", folder.ID);
        await Pull();
        Assert.Equal(["Photos", "Photos/Lake.jpg"], tree.Paths);
        Assert.False(tree.Find("Photos/Lake.jpg")!.IsHydrated);
    }

    [Fact]
    public async Task NewFileUploadsOnceAndStaysPut()
    {
        await Pull();
        tree.Write("Notes.txt", "one");
        Assert.Empty(await Push("Notes.txt"));
        Assert.Equal("one", server.Text("Notes.txt"));
        await Pull();
        await Push("Notes.txt");
        Assert.Equal(1, server.Uploads);
        Assert.Equal(["Notes.txt"], tree.Paths);
        Assert.True(tree.Find("Notes.txt")!.IsHydrated);
    }

    [Fact]
    public async Task FolderDroppedInBringsItsContents()
    {
        await Pull();
        tree.MakeFolder("Trip");
        tree.MakeFolder("Trip/Day 1");
        tree.Write("Trip/Day 1/Map.txt", "map");
        await Push("Trip");
        Assert.Equal("map", server.Text("Trip/Day 1/Map.txt"));
    }

    [Fact]
    public async Task ChangeOnlyForAFileInANewFolderMakesTheFolderFirst()
    {
        await Pull();
        tree.MakeFolder("Trip");
        tree.Write("Trip/Map.txt", "map");
        await Push("Trip/Map.txt");
        Assert.Equal("map", server.Text("Trip/Map.txt"));
    }

    [Fact]
    public async Task EditUploadsOverTheItem()
    {
        var item = server.AddFile("Notes.txt", "one");
        await Pull();
        tree.Write("Notes.txt", "two");
        await Push("Notes.txt");
        Assert.Equal("two", server.Text("Notes.txt"));
        Assert.Equal(item.ID, server.Find("Notes.txt")!.ID);
    }

    [Fact]
    public async Task EditOnBothSidesKeepsBoth()
    {
        var item = server.AddFile("Notes.txt", "one");
        await Pull();
        tree.Write("Notes.txt", "mine");
        server.Edit(item.ID, "theirs");
        await Pull();
        Assert.Equal("mine", tree.Read("Notes.txt"));
        await Push("Notes.txt");
        Assert.Equal("theirs", server.Text("Notes.txt"));
        Assert.Equal("mine", server.Text(Copy));
        Assert.Equal("theirs", tree.Read("Notes.txt"));
        Assert.Equal("mine", tree.Read(Copy));

        // The next save builds on their version, rather than undoing it.
        tree.Write("Notes.txt", "both");
        await Push("Notes.txt");
        Assert.Equal("both", server.Text("Notes.txt"));
    }

    [Fact]
    public async Task SaveThatReplacesTheFileIsAnEdit()
    {
        var item = server.AddFile("Report.docx", "one");
        await Pull();
        // Word: the old file moves aside, a new one takes its name, the old one goes.
        tree.Hydrate("Report.docx");
        tree.Move("Report.docx", "8F2A.tmp");
        tree.Write("Report.docx", "two");
        tree.Delete("8F2A.tmp");
        await Push("Report.docx", "8F2A.tmp");
        Assert.Equal("two", server.Text("Report.docx"));
        Assert.Equal(item.ID, server.Find("Report.docx")!.ID);
        Assert.Equal(["Report.docx"], server.Names);
    }

    [Fact]
    public async Task SaveStillUnderWayKeepsTheItem()
    {
        var item = server.AddFile("Report.docx", "one");
        await Pull();
        tree.Hydrate("Report.docx");
        tree.Move("Report.docx", "8F2A.tmp");
        tree.Write("Report.docx", "two");
        var again = await Push("Report.docx", "8F2A.tmp");
        Assert.Equal(item.ID, server.Find("Report.docx")!.ID);
        Assert.Equal("two", server.Text("Report.docx"));
        Assert.Equal(["Report.docx"], server.Names);

        // Still there later: a backup the app keeps, so a file of its own. The item never moves to it.
        while (again.Count > 0) again = await Push([.. again]);
        Assert.Equal(item.ID, server.Find("Report.docx")!.ID);
        Assert.Equal("one", server.Text("8F2A.tmp"));
    }

    [Fact]
    public async Task MoveIsAMoveNotADeletion()
    {
        var folder = server.AddFolder("Old");
        var file = server.AddFile("Notes.txt", "one", folder.ID);
        server.AddFolder("New");
        await Pull();
        tree.Move("Old/Notes.txt", "New/Renamed.txt");
        await Push("Old/Notes.txt", "New/Renamed.txt");
        Assert.Equal(file.ID, server.Find("New/Renamed.txt")!.ID);
        Assert.Equal(0, server.Uploads);
    }

    [Fact]
    public async Task ChangingOnlyTheCaseRenames()
    {
        var item = server.AddFile("notes.txt", "one");
        await Pull();
        tree.Move("notes.txt", "Notes.txt");
        await Push("notes.txt", "Notes.txt");
        Assert.Equal(item.ID, server.Find("Notes.txt")!.ID);
    }

    [Fact]
    public async Task RenamesAndMovesArriveFromTheServer()
    {
        var folder = server.AddFolder("Work");
        var file = server.AddFile("Notes.txt", "one");
        await Pull();
        server.Rename(file.ID, "Plan.txt", folder.ID);
        server.Rename(folder.ID, "Projects");
        await Pull();
        Assert.Equal(["Projects", "Projects/Plan.txt"], tree.Paths);
    }

    [Fact]
    public async Task DeletionsGoBothWays()
    {
        var one = server.AddFile("One.txt", "1");
        server.AddFile("Two.txt", "2");
        await Pull();
        server.Trash(one.ID);
        await Pull();
        Assert.Equal(["Two.txt"], tree.Paths);
        tree.Delete("Two.txt");
        await Push("Two.txt");
        Assert.Empty(server.Names);
    }

    [Fact]
    public async Task DeletingAFileThatChangedElsewhereBringsItBack()
    {
        var item = server.AddFile("Notes.txt", "one");
        await Pull();
        tree.Delete("Notes.txt");
        server.Edit(item.ID, "newer");
        await Pull();
        await Push("Notes.txt");
        Assert.Equal("newer", server.Text("Notes.txt"));
        Assert.Equal("newer", tree.Read("Notes.txt"));
    }

    [Fact]
    public async Task EditToAFileDeletedElsewhereIsKept()
    {
        var item = server.AddFile("Notes.txt", "one");
        await Pull();
        tree.Write("Notes.txt", "mine");
        server.Trash(item.ID);
        await Pull();
        Assert.Equal("mine", tree.Read("Notes.txt"));
        await Push("Notes.txt");
        Assert.Equal("mine", server.Text("Notes.txt"));
    }

    [Fact]
    public async Task MissingFolderNeverDeletesAnything()
    {
        server.AddFile("Notes.txt", "one");
        await Pull();
        tree.Delete("Notes.txt");
        tree.RootExists = false;
        await Assert.ThrowsAsync<SyncRootMissingException>(() => engine.PushEverythingAsync(Cancel));
        Assert.Equal(["Notes.txt"], server.Names);
    }

    [Fact]
    public async Task LeavingASharedFolderAsksFirst()
    {
        server.AddFolder("Family", space: Guid.NewGuid());
        await Pull();
        observer.AllowDeletion = false;
        tree.Delete("Family");
        await Push("Family");
        Assert.Equal(["Family"], Assert.Single(observer.Asked).SharedFolders);
        Assert.Equal(["Family"], server.Names);
        Assert.Equal(["Family"], tree.Paths);
    }

    [Fact]
    public async Task ReadOnlyItemsGoBackWhereTheyWere()
    {
        var item = server.AddFile("Notes.txt", "one");
        server.ReadOnly.Add(item.ID);
        await Pull();
        tree.Move("Notes.txt", "Mine.txt");
        await Push("Notes.txt", "Mine.txt");
        Assert.Equal(["Notes.txt"], tree.Paths);
        tree.Delete("Notes.txt");
        await Push("Notes.txt");
        Assert.Equal(["Notes.txt"], tree.Paths);
        Assert.NotEmpty(observer.Issues);
    }

    [Fact]
    public async Task FileInUseIsUpdatedOnceItCloses()
    {
        var item = server.AddFile("Notes.txt", "one");
        await Pull();
        tree.InUse.Add("Notes.txt");
        server.Edit(item.ID, "two");
        await Pull();
        Assert.Equal([item.ID], database.WaitingForRefresh());
        tree.InUse.Clear();
        await Pull();
        Assert.Empty(database.WaitingForRefresh());
        Assert.Equal(2, database.Get(item.ID)!.ContentVersion);
    }

    [Fact]
    public async Task TouchedFileDoesNotUpload()
    {
        server.AddFile("Notes.txt", "one");
        await Pull();
        tree.Hydrate("Notes.txt");
        tree.Touch("Notes.txt");
        await Push("Notes.txt");
        Assert.Equal(0, server.Uploads);
        Assert.True(tree.Find("Notes.txt")!.IsInSync);
    }

    [Fact]
    public async Task NamesWindowsCannotHoldStayAsTheyAreOnTheServer()
    {
        var item = server.AddFile("Plan: v2?.txt", "one");
        server.AddFile("plan.txt", "a");
        server.AddFile("Plan.txt", "b");
        await Pull();
        Assert.Contains("Plan： v2？.txt", tree.Paths);
        Assert.Equal(3, tree.Paths.Count());
        tree.Write("Plan： v2？.txt", "two");
        await engine.PushEverythingAsync(Cancel);
        Assert.Equal("two", server.Text("Plan: v2?.txt"));
        Assert.Equal(item.ID, server.Find("Plan: v2?.txt")!.ID);
        Assert.Contains("plan.txt", server.Names);
        Assert.Contains("Plan.txt", server.Names);
    }

    [Fact]
    public async Task ExpiredAnchorListsAgainAndDropsWhatIsGone()
    {
        var gone = server.AddFile("Gone.txt", "1");
        await Pull();
        server.Trash(gone.ID);
        server.AddFile("New.txt", "2");
        server.OldestAnchor = long.MaxValue;
        await Pull();
        Assert.Equal(["New.txt"], tree.Paths);
    }

    [Fact]
    public async Task FilesAlreadyThereAreMatchedByContent()
    {
        server.AddFile("Same.txt", "same");
        server.AddFile("Other.txt", "theirs");
        tree.Write("Same.txt", "same");
        tree.Write("Other.txt", "mine");
        await Pull();
        await engine.PushEverythingAsync(Cancel);
        Assert.Equal(["Other (PC conflicted copy).txt", "Other.txt", "Same.txt"], server.Names);
        Assert.Equal("theirs", tree.Read("Other.txt"));
        Assert.Equal(1, server.Uploads);
    }

    [Fact]
    public async Task KeepAndFreeUpFollowThePin()
    {
        server.AddFile("Notes.txt", "one");
        await Pull();
        tree.Pin("Notes.txt", PinState.Pinned);
        await Push("Notes.txt");
        Assert.True(tree.Find("Notes.txt")!.IsHydrated);
        tree.Pin("Notes.txt", PinState.Unpinned);
        await Push("Notes.txt");
        Assert.False(tree.Find("Notes.txt")!.IsHydrated);
    }

    [Fact]
    public async Task LitterIsLeftAlone()
    {
        await Pull();
        tree.Write("~$Report.docx", "lock");
        tree.Write("desktop.ini", "x");
        await engine.PushEverythingAsync(Cancel);
        Assert.Empty(server.Names);
    }

    [Fact]
    public async Task LosingTheDatabaseNeverMakesAnOldCopyCurrent()
    {
        var same = server.AddFile("Same.txt", "same");
        var old = server.AddFile("Old.txt", "one");
        var edited = server.AddFile("Edited.txt", "one");
        await Pull();
        foreach (var item in new[] { "Same.txt", "Old.txt" }) tree.Hydrate(item);
        tree.Write("Edited.txt", "mine");
        database.Clear();
        server.Edit(old.ID, "two");
        server.Edit(edited.ID, "theirs");

        await Pull();
        await engine.PushEverythingAsync(Cancel);
        Assert.True(tree.Find("Same.txt")!.IsHydrated);
        Assert.Equal(same.ID, tree.Find("Same.txt")!.ItemID);
        Assert.Equal("two", tree.Read("Old.txt"));
        Assert.Equal("theirs", server.Text("Edited.txt"));
        Assert.Equal("mine", server.Text("Edited (PC conflicted copy).txt"));
    }

    [Fact]
    public async Task OneRefusedFileDoesNotStopTheRest()
    {
        await Pull();
        server.Blocked.Add("Big.mov");
        tree.Write("Big.mov", "big");
        tree.Write("Notes.txt", "one");
        Assert.Equal(["Big.mov"], await Push("Big.mov", "Notes.txt"));
        Assert.Equal("one", server.Text("Notes.txt"));
    }
}
