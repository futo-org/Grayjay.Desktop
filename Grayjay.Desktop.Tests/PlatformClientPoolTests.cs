using Grayjay.ClientServer.Pooling;
using Grayjay.Engine;
using Microsoft.ClearScript.JavaScript;

namespace Grayjay.Desktop.Tests;

[TestClass]
public class PlatformClientPoolTests
{
    private const string Script = """
        source.enable = () => {};
        source.searchSuggestions = () => new Promise(resolve => { globalThis.finishSearch = () => resolve(['done']); });
        """;

    private sealed class Parent : GrayjayPlugin
    {
        public int Copies;
        public ManualResetEventSlim? CreationStarted;
        public ManualResetEventSlim? AllowCreation;
        public bool FailNextCopy;

        public Parent() : base(new PluginConfig { ID = Guid.NewGuid().ToString(), Name = "Pool test" }, Script)
        {
            Initialize();
        }

        public override GrayjayPlugin GetCopy(bool privateCopy = false, Options options = null!)
        {
            Interlocked.Increment(ref Copies);
            CreationStarted?.Set();
            if (AllowCreation != null && !AllowCreation.Wait(TimeSpan.FromSeconds(5)))
                throw new TimeoutException("Test did not release client creation");
            if (FailNextCopy)
            {
                FailNextCopy = false;
                throw new InvalidOperationException("copy failed");
            }
            return new GrayjayPlugin(Config, Script);
        }
    }

    private static void MarkAsync(GrayjayPlugin plugin)
        => ((IJavaScriptObject)plugin.RawEvaluate("Promise.resolve({})")).ToV8ValueObjectBlocking(plugin.Config);

    [TestMethod]
    [Timeout(15000)]
    public async Task ReusesAsyncClientThatFinishesWhileWaitingInsteadOfCreatingAnother()
    {
        using var parent = new Parent();
        var pool = new PlatformClientPool(parent);
        var client = pool.GetClient(3);
        var search = Task.Run(() => client.SearchSuggestions("test"));
        Assert.IsTrue(SpinWait.SpinUntil(() => client.PromiseWaitCount > 0, 5000));
        var waiting = Task.Run(() => pool.GetClient(3));
        await Task.Delay(50);
        Assert.IsFalse(waiting.IsCompleted);
        client.RawExecute("finishSearch()");
        await search.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreSame(client, await waiting.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.AreEqual(1, parent.Copies);
    }

    [TestMethod]
    [Timeout(15000)]
    public async Task ExpandsPoolAfterBoundedWaitAndSelectsFreeClient()
    {
        using var parent = new Parent();
        var pool = new PlatformClientPool(parent);
        var busy = pool.GetClient(2);
        var search = Task.Run(() => busy.SearchSuggestions("test"));
        Assert.IsTrue(SpinWait.SpinUntil(() => busy.PromiseWaitCount > 0, 5000));
        try
        {
            var free = await Task.Run(() => pool.GetClient(2)).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.AreNotSame(busy, free);
            Assert.AreSame(free, pool.GetClient(2));
            Assert.AreEqual(2, parent.Copies);
            Assert.AreSame(free, pool.GetClient(2));
        }
        finally { busy.RawExecute("finishSearch()"); }
        await search.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [TestMethod]
    [Timeout(15000)]
    public async Task ConcurrentCreationWaitsForExistingCopyAndDoesNotExceedCapacity()
    {
        using var parent = new Parent();
        MarkAsync(parent);
        using var started = parent.CreationStarted = new ManualResetEventSlim();
        using var release = parent.AllowCreation = new ManualResetEventSlim();
        var pool = new PlatformClientPool(parent);
        var first = Task.Run(() => pool.GetClient(1));
        Assert.IsTrue(started.Wait(TimeSpan.FromSeconds(5)));
        var second = Task.Run(() => pool.GetClient(1));
        try
        {
            await Task.Delay(50);
            Assert.IsFalse(second.IsCompleted);
            Assert.AreEqual(1, parent.Copies);
        }
        finally { release.Set(); }
        var clients = await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreSame(clients[0], clients[1]);
        Assert.AreEqual(1, parent.Copies);
    }

    [TestMethod]
    [Timeout(15000)]
    public void FailedCreationReleasesCapacityAndStoppedPoolRejectsCalls()
    {
        using var parent = new Parent { FailNextCopy = true };
        var pool = new PlatformClientPool(parent);
        Assert.ThrowsException<InvalidOperationException>(() => pool.GetClient(1));
        var client = pool.GetClient(1);
        Assert.IsTrue(client.IsInitialized);
        parent.Disable();
        Assert.IsTrue(pool.IsDead);
        Assert.IsFalse(client.IsInitialized);
        Assert.ThrowsException<InvalidOperationException>(() => pool.GetClient(1));
    }

    [TestMethod]
    [Timeout(15000)]
    public async Task ParentStoppingDuringCreationDisposesTheNewClient()
    {
        using var parent = new Parent();
        using var started = parent.CreationStarted = new ManualResetEventSlim();
        using var release = parent.AllowCreation = new ManualResetEventSlim();
        var pool = new PlatformClientPool(parent);
        var creating = Task.Run(() => pool.GetClient(1));
        Assert.IsTrue(started.Wait(TimeSpan.FromSeconds(5)));
        parent.Disable();
        release.Set();
        await Assert.ThrowsExceptionAsync<InvalidOperationException>(async () => await creating.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.IsTrue(pool.IsDead);
    }

    [TestMethod]
    [Timeout(15000)]
    public void PoolDiesOnlyOnce()
    {
        using var parent = new Parent();
        var pool = new PlatformClientPool(parent);
        int deaths = 0;
        pool.OnDead += (_, _) => deaths++;
        parent.Disable();
        parent.Initialize();
        parent.Disable();
        Assert.AreEqual(1, deaths);
    }

    [TestMethod]
    [Timeout(15000)]
    public void EveryRestartReplacesThePooledClients()
    {
        using var parent = new Parent();
        var channels = new PlatformMultiClientPool("channels");
        var pagers = new PlatformMultiClientPool("pagers");
        // Only used before the first restart, like the channels of a source.
        channels.GetClientPooled(parent);
        for (int i = 0; i < 3; i++)
        {
            var client = pagers.GetClientPooled(parent);
            parent.Disable();
            Assert.IsFalse(client.IsInitialized, "restart " + i);
            parent.Initialize();
            Assert.AreNotSame(client, pagers.GetClientPooled(parent), "restart " + i);
        }
    }
}
