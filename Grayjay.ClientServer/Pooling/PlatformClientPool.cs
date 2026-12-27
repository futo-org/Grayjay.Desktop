using Grayjay.ClientServer.Controllers;
using Grayjay.Desktop.POC;
using Grayjay.Desktop.POC.Port.States;
using Grayjay.Engine;
using System.Net;
using System.Diagnostics;

using Logger = Grayjay.Desktop.POC.Logger;

namespace Grayjay.ClientServer.Pooling
{
    public class PlatformClientPool
    {
        private readonly GrayjayPlugin _parent;
        private readonly Dictionary<GrayjayPlugin, int> _pool = new Dictionary<GrayjayPlugin, int>();
        private int _poolCounter = 0;
        private int _inFlight;
        private const int AsyncWaitForFreeMs = 300;
        private const int AsyncWaitForCreationMs = 5000;
        private const int AsyncWaitPollMs = 10;
        private readonly string _poolName;

        public bool IsDead { get; private set; } = false;
        public event Action<GrayjayPlugin, PlatformClientPool> OnDead;

        public PlatformClientPool(GrayjayPlugin parentClient, string? name = null)
        {
            _poolName = name;
            if (!(parentClient is GrayjayPlugin))
                throw new ArgumentException("Pooling only supported for JSClients right now");
            _parent = parentClient;

            Logger.Info<PlatformClientPool>($"Pool for {_parent.Config.Name} was started");

            void OnParentStopped(GrayjayPlugin plugin)
            {
                if (parentClient == plugin)
                {
                    // The client gets a new pool when it restarts.
                    parentClient.OnStopped -= OnParentStopped;
                    GrayjayPlugin[] clients;
                    lock (_pool)
                    {
                        IsDead = true;
                        clients = _pool.Keys.ToArray();
                    }
                    OnDead?.Invoke(parentClient, this);
                    foreach (var client in clients)
                        client.Disable();
                }
            }
            parentClient.OnStopped += OnParentStopped;
        }

        public GrayjayPlugin GetClient(int capacity)
        {
            if (capacity < 1)
                throw new ArgumentException("Capacity should be at least 1");

            var started = Stopwatch.StartNew();
            long freeWaitStarted = 0;
            while (true)
            {
                lock (_pool)
                {
                    if (IsDead)
                        throw new InvalidOperationException("Plugin pool is stopped");
                    var free = _pool.Keys.FirstOrDefault(client => !client.IsBusy);
                    if (free != null)
                    {
                        _pool[free] = ++_poolCounter;
                        return free;
                    }

                    long now = started.ElapsedMilliseconds;
                    if (_inFlight > 0)
                        freeWaitStarted = now;
                    bool withinLimit = _inFlight > 0
                        ? now < AsyncWaitForCreationMs
                        : now - freeWaitStarted < AsyncWaitForFreeMs;
                    bool asyncPool = _parent.PromiseWaitCount > 0 || _pool.Keys.Any(client => client.PromiseWaitCount > 0);
                    bool shouldWait = (_inFlight > 0 || _pool.Count > 0) && withinLimit && asyncPool;
                    if (!shouldWait)
                    {
                        if (_pool.Count + _inFlight < capacity || (_pool.Count == 0 && _inFlight == 0))
                        {
                            _inFlight++;
                            break;
                        }
                        if (_pool.Count > 0)
                        {
                            var lru = _pool.OrderBy(pair => pair.Value).First().Key;
                            _pool[lru] = ++_poolCounter;
                            return lru;
                        }
                    }
                }
                Thread.Sleep(AsyncWaitPollMs);
            }

            GrayjayPlugin? created = null;
            try
            {
                Logger.Info<PlatformClientPool>($"Started additional [{_parent.Config.Name}] client in pool [{_poolName}]");
                created = _parent.GetCopy();
                created.OnLog += (config, msg) => Logger.i("Plugin [" + config.Name + "]", msg);
                created.OnToast += (a, b) => StateUI.Toast($"[{a.Name}] " + b);
                StatePlatform.InitializeClient(created);
                lock (_pool)
                {
                    if (IsDead)
                        throw new InvalidOperationException("Plugin pool stopped while creating a client");
                    _pool[created] = ++_poolCounter;
                }
                return created;
            }
            catch
            {
                created?.Dispose();
                throw;
            }
            finally
            {
                lock (_pool)
                    _inFlight--;
            }
        }

        public static string TAG => "PlatformClientPool";
    }
}
