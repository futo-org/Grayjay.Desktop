using Futo.PlatformPlayer.States;
using Grayjay.ClientServer;
using Grayjay.ClientServer.Controllers;
using Grayjay.ClientServer.Developer;
using Grayjay.ClientServer.Exceptions;
using Grayjay.ClientServer.Models;
using Grayjay.ClientServer.Models.Sources;
using Grayjay.ClientServer.Pagers;
using Grayjay.ClientServer.Pooling;
using Grayjay.ClientServer.Settings;
using Grayjay.ClientServer.States;
using Grayjay.ClientServer.Store;
using Grayjay.Engine;
using Grayjay.Engine.Exceptions;
using Grayjay.Engine.Models.Capabilities;
using Grayjay.Engine.Models.Channel;
using Grayjay.Engine.Models.Comments;
using Grayjay.Engine.Models.Detail;
using Grayjay.Engine.Models.Feed;
using Grayjay.Engine.Models.Live;
using Grayjay.Engine.Models.Playback;
using Grayjay.Engine.Pagers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.RegularExpressions;
using System.Web;

namespace Grayjay.Desktop.POC.Port.States
{
    public static class StatePlatform
    {
        public static string TAG = "StatePlatform";

        public const string TYPE_SHORTS = "SHORTS";

        private static StringArrayStore _enabledClientsPersistent = new StringArrayStore("enabledClients", Array.Empty<string>()).Load();

        private static List<GrayjayPlugin> _availableClients = new List<GrayjayPlugin>();
        private static List<GrayjayPlugin> _enabledClients = new List<GrayjayPlugin>();

        private static object _clientsLock = new object();

        //ClientPools are used to isolate plugin usage of certain components from others
        //This prevents for example a background task like subscriptions from blocking a user from opening a video
        //It also allows parallel usage of plugins that would otherwise be impossible.
        //Pools always follow the behavior of the base client. So if user disables a plugin, it kills all pooled clients.
        //Each pooled client adds additional memory usage.
        //WARNING: Be careful with pooling some calls, as they might use the plugin subsequently afterwards. For example pagers might block plugins in future calls.
        private static PlatformMultiClientPool _mainClientPool = new PlatformMultiClientPool("Main", 2); //Used for all main user events, generally user critical
        private static PlatformMultiClientPool _utilityClientPool = new PlatformMultiClientPool("Utility", 2); //Used for all main user events, generally user critical
        private static PlatformMultiClientPool _pagerClientPool = new PlatformMultiClientPool("Pagers", 2); //Used primarily for calls that result in front-end pagers, preventing them from blocking other calls.
        private static PlatformMultiClientPool _channelClientPool = new PlatformMultiClientPool("Channels", 6);// GrayjaySettings.Instance.Subscriptions.SubscriptionConcurrency); //Used primarily for subscription/background channel fetches
        private static PlatformMultiClientPool _trackerClientPool = new PlatformMultiClientPool("Trackers", 1); //Used exclusively for playback trackers
        private static PlatformMultiClientPool _liveEventClientPool = new PlatformMultiClientPool("LiveEvents", 1); //Used exclusively for live events

        private static Dictionary<string, string> _icons = new Dictionary<string, string>();

        private static event Action<bool> OnSourcesAvailableChanged;
        private static event Action<GrayjayPlugin> OnSourceEnabled;
        private static event Action<GrayjayPlugin> OnSourceDisabled;
        private static event Action OnDevSourceChanged;

        private static bool _didStartup = false;

        private static Regex REGEX_PAGER_REF = new Regex("[a-zA-Z]://grayjay\\.internal/refPager");
        private static ConcurrentDictionary<string, WeakReference<RefPager<PlatformContent>>> _refPagers = new ConcurrentDictionary<string, WeakReference<RefPager<PlatformContent>>>(); 
        public static void RegisterRefPager(RefPager<PlatformContent> refPager)
        {
            _refPagers.TryAdd(refPager.ID, new WeakReference<RefPager<PlatformContent>>(refPager));
        }

        static StatePlatform()
        {
            Logger.w(nameof(StatePlatform), "StatePlatform Initialize");
            //UpdateAvailableClients(true).GetAwaiter().GetResult();

            OnSourcesAvailableChanged += (asd) =>
            {
                GrayjayServer.Instance?.WebSocket?.Broadcast("", "PluginAvailable", "");
            };
            OnSourceEnabled += (client) =>
            {
                GrayjayServer.Instance?.WebSocket?.Broadcast(client.ID, "PluginEnabled", client.ID);
                //StateUI.Toast($"Source [{client.Config.Name}] enabled");
            };
            OnSourceDisabled += (client) =>
            {
                GrayjayServer.Instance?.WebSocket?.Broadcast(client.ID, "PluginDisabled", client.ID);
                //StateUI.Toast($"Source [{client.Config.Name}] disabled");
            };
            StatePlugins.OnPluginSettingsChanged += async (plugin, needReload) =>
            {
                var client = GetClient(plugin.Config.ID);
                Logger.i(nameof(StatePlatform), $"Client [{plugin.Config.Name}] settings changed, reloading");
                client.UpdateDescriptor(plugin);
                await ReloadClient(plugin.Config.ID, needReload);
                StateWebsocket.SourceSettingsApplied();
            };
            StatePlugins.OnPluginAuthChanged += async (plugin) =>
            {
                var client = GetClient(plugin.Config.ID);
                Logger.i(nameof(StatePlatform), $"Client [{plugin.Config.Name}] auth changed, reloading");
                await ReloadClient(plugin.Config.ID, true);
            };
            StatePlugins.OnPluginCaptchaChanged += async (plugin) =>
            {
                var client = GetClient(plugin.Config.ID);
                Logger.i(nameof(StatePlatform), $"Client [{plugin.Config.Name}] captcha changed, reloading");
                await ReloadClient(plugin.Config.ID, true);
            };
            PlatformNestedMedia.SetPluginResolver((url) =>
            {
                var contentPlugin = GetContentClientOrNull(url);
                if (contentPlugin != null)
                    return (contentPlugin.ID, contentPlugin.Config.Name, contentPlugin.Config.AbsoluteIconUrl);
                else
                    return (null, null, null);
            });
        }

        public static void InjectPlugin(GrayjayPlugin plugin)
        {
            ClientsLock(() =>
            {
                if (!_availableClients.Any(x => x.Config.ID == plugin.Config.ID))
                    _availableClients.Add(plugin);
            });
        }
        public static string InjectDevPlugin(PluginConfig config, string source)
        {
            string devId = StateDeveloper.DEV_ID;
            string originalId = config.ID;
            config.ID = devId;

            ClientsLock(() =>
            {
                var enabledExisting = _enabledClients.Where(x => x is GrayjayPlugin).ToList();
                var isEnabled = enabledExisting.Any();
                foreach (var enabled in enabledExisting)
                    enabled.Disable();


                _enabledClients.RemoveAll(x => x is DevGrayjayPlugin);
                _availableClients.RemoveAll(x => x is DevGrayjayPlugin);


                DevGrayjayPlugin newClient = new DevGrayjayPlugin(new PluginDescriptor(config), originalId, source);
                StatePlugins.RegisterDescriptor(newClient.Descriptor);
                devId = newClient.DevID;
                try
                {
                    StateDeveloper.Instance.InitializeDev(devId);
                    if (isEnabled)
                    {
                        _enabledClients.Add(newClient);
                        InitializeClient(newClient);
                    }
                    _availableClients.Add(newClient);
                }
                catch (Exception ex)
                {
                    Logger.e(nameof(StatePlatform), $"Failed to initialize DevPlugin: {ex.Message}", ex);
                    StateDeveloper.Instance.LogDevException(devId, $"Failed to initialize due to: {ex.Message}");
                }
            });
            OnDevSourceChanged?.Invoke();
            return devId;
        }

        /// <summary>
        /// Evaluates the plugin script, noting for the Widevine restart prompt whether DRM was available at that point.
        /// </summary>
        internal static void InitializeClient(GrayjayPlugin client)
        {
            StateWidevine.NoteClientEvaluating(GetClientScript(client));
            client.Initialize();
            // The engine doesn't define this type, and plugins only report Shorts support when it exists.
            client.RawExecute($"Type.Feed.Shorts ??= '{TYPE_SHORTS}';");
            // Plugins mark Shorts with isShort, which the engine's PlatformVideo drops.
            client.RawExecute("""
                PlatformVideo = class extends PlatformVideo {
                    constructor(obj) {
                        super(obj);
                        this.isShort = obj?.isShort ?? false;
                    }
                };
                """);
        }

        public static PlatformVideo AddShortMetadata(PlatformVideo video)
        {
            try
            {
                // Replaced instead of changed, because the video can be getting saved to the cache.
                if (!video.Metadata.ContainsKey("isShort") && video.GetUnderlyingObject()?.GetProperty("isShort") is true)
                    video.Metadata = new Dictionary<string, object>(video.Metadata) { ["isShort"] = true };
            }
            catch (ObjectDisposedException)
            {
                // The plugin was updated or disabled after the feed loaded.
            }
            return video;
        }

        private static string? GetClientScript(GrayjayPlugin client)
        {
            if (client is DevGrayjayPlugin devClient)
            {
                return devClient.DevScript;
            }

            try
            {
                return StatePlugins.GetPluginScript(client.Config.ID);
            }
            catch (Exception ex)
            {
                Logger.Warning(nameof(StatePlatform), $"Could not read the script of [{client.Config.Name}] for the Widevine check: {ex.Message}");
                return null;
            }
        }


        public static void WarmUpPlayback()
        {
            var lastUrl = StateHistory.GetHistoryPager().GetResults().FirstOrDefault()?.Video?.Url;
            if (lastUrl != null)
                GetContentClientOrNull(lastUrl)?.FromPool(_mainClientPool).EnsureEnabled();
        }

        public static IPlatformContentDetails GetContentDetails(string url)
        {
            if (REGEX_PAGER_REF.IsMatch(url))
            {
                var uri = new Uri(url);
                var query = HttpUtility.ParseQueryString(uri.Query);
                var queryKeys = query.AllKeys;
                if(!queryKeys.Contains("pagerId") || !queryKeys.Contains("itemId"))
                    throw new ArgumentException("Url misses pagerId or itemId");

                bool found = _refPagers.TryGetValue(query["pagerId"], out var pagerRef);
                if (!found)
                    throw new ArgumentException("RefPager does not exists");
                bool available = pagerRef.TryGetTarget(out var pager);
                if (!available)
                    throw new ArgumentException("RefPager no longer available");
                var item = pager.FindRef(query["itemId"], true);
                if (!(item.Object is IPlatformContentDetails))
                    throw new ArgumentException("RefItem is not a detail object");
                return item.Object as IPlatformContentDetails;
            }

            return GetContentClient(url)
                .FromPool(_mainClientPool)
                .GetContentDetails(url);
        }

        public static List<Chapter> GetContentChapters(string url)
        {
            var baseClient = GetContentClientOrNull(url);
            if (baseClient == null)
                return null;
            var client = baseClient.FromPool(_mainClientPool);
            return client.GetContentChapters(url);
        }

        public static LiveChatWindowDescriptor GetLiveChatWindow(string url)
        {
            var baseClient = GetContentClientOrNull(url);
            if (baseClient == null)
                return null;

            //TODO: Remove when compatibility is solved.
            if (true)//GrayjaySettings.Instance.Playback.HideBrokenLivechats)
            {
                switch (baseClient.ID)
                {
                    case "cf8ea74d-ad9b-489e-a083-539b6aa8648c":
                        return new LiveChatWindowDescriptor("This plugin's livechat is currently not yet supported on Desktop.");
                    default:
                        break;
                }
            }
            return baseClient.GetLiveChatWindow(url);
        }

        public static IPager<PlatformComment> GetComments(string url)
            => GetContentClient(url)
                .FromPool(_mainClientPool)
                .GetComments(url);

        public static IPager<PlatformLiveEvent> GetLiveEvents(string url)
            => GetContentClient(url)
                .FromPool(_mainClientPool)
                .GetLiveEvents(url);


        public static IPager<PlatformComment> GetComments(PlatformVideoDetails video)
        {
            var client = GetContentClient(video.Url);
            if(!client.Capabilities.HasGetComments)
                return new EmptyPager<PlatformComment>();
            return client
                .FromPool(_utilityClientPool)
                .GetComments(video.Url);
        }

        public static IPager<PlatformComment> GetSubComments(PlatformComment comment)
            => GetContentClient(comment.ContextUrl)
                .FromPool(_utilityClientPool)
                .GetSubComments(comment);

        private static Dictionary<string, string[]>? GetClientSpecificFilters(ResultCapabilities capabilities, Dictionary<string, string[]>? filters)
        {
            if (filters == null)
                return null;

            foreach (var filter in filters)
            {
                var capabilityFilter = capabilities.Filters.FirstOrDefault(f => f.IDOrName == filter.Key);
                if (capabilityFilter == null)
                    continue;

                
            }

            var mappedFilters = filters.ToDictionary(
                pair => pair.Key,
                pair => pair.Value
                    .Select(v => capabilities.Filters
                        .FirstOrDefault(g => g.IDOrName == pair.Key)?
                        .Filters.FirstOrDefault(f => f.IDOrName == v)?.Value)
                    .Where(value => value != null)
                    .Select(value => value!)
                    .ToArray());

            return mappedFilters;
        }

        public static IPager<PlatformContent> SearchLazy(string query, string? type = null, string? order = null, Dictionary<string, string[]>? filters = null, List<string>? excludeClientIds = null)
        {
            return CreateDistributedLazyPager(
                (client) => (excludeClientIds != null ? !excludeClientIds.Contains(client.ID) : true) && (client.Descriptor?.AppSettings?.TabEnabled?.EnableSearch ?? false),
                (client) => new ModifyPager<PlatformContent>(
                    client.FromPool(_pagerClientPool).Search(query, type, order, GetClientSpecificFilters(PluginConfigState.FromClient(client).CapabilitiesSearch, filters)),
                    (x) => x is PlatformVideo video ? AddShortMetadata(video) : x),
                (client, task) => new PlatformContentPlaceholder(client.Config)
            );
        }
        public static IPager<PlatformContent> SearchChannelsLazy(string query, List<string>? excludeClientIds = null)
        {
            return CreateDistributedLazyPager(
                (client) => client.Capabilities.HasChannelSearch && (excludeClientIds != null ? !excludeClientIds.Contains(client.ID) : true),
                (client) => client.FromPool(_pagerClientPool).SearchChannelsAsContent(query),
                (client, task) => new PlatformContentPlaceholder(client.Config)
            );
        }
        public static IPager<PlatformContent> SearchPlaylistsLazy(string query, List<string>? excludeClientIds = null)
        {
            return CreateDistributedLazyPager(
                (client) => 
                    client.Capabilities.HasSearchPlaylists && (excludeClientIds != null ? !excludeClientIds.Contains(client.ID) : true),
                (client) => client.FromPool(_pagerClientPool).SearchPlaylists(query),
                (client, task) => new PlatformContentPlaceholder(client.Config)
            );
        }

        public static PlatformPlaylistDetails? GetPlaylist(string url)
        {
            var plugin = GetPlaylistClientOrNull(url);
            if (plugin == null) {
                return null;
            }

            if (!plugin.Capabilities.HasGetPlaylist) {
                return null;
            }
            

            return plugin.GetPlaylist(url);
        }

        public static List<string> SearchSuggestions(string query)
        {
            var client = _enabledClients.FirstOrDefault(c => c.Capabilities.HasSearchSuggestions);
            if (client == null)
                return [];
            return client.SearchSuggestions(query);
        }

        public static async Task<IPager<PlatformContent>> GetHome()
        {
            List<string> clientIdsOngoing = new List<string>();
            List<GrayjayPlugin> clients = GetEnabledClients().Where(x => true).ToList();

            var pageTasks = clients
                .Select(client =>
                {
                    return (client, StateApp.ThreadPool.Run(() =>
                    {
                        lock (clientIdsOngoing)
                            clientIdsOngoing.Add(client.Config.ID);
                        return client.FromPool(_pagerClientPool).GetHome();
                    }));
                });

            Dictionary<IPager<PlatformContent>, float> pages = new Dictionary<IPager<PlatformContent>, float>();
            foreach(var page in pageTasks)
            {
                pages.Add(await page.Item2, 1f);
            }

            var pager = new MultiDistributionPager<PlatformContent>(pages, true);
            pager.Initialize();
            return pager;
        }
        public static IPager<PlatformContent> GetHomeLazy(Func<PlatformContent, PlatformContent> modifier = null, Func<int> requiredSize = null)
        {
            return CreateDistributedLazyPager(
                (client) => client.Descriptor.AppSettings.TabEnabled.EnableHome,
                (client) => {
                    try
                    {
                        for (int i = 0; i < 2; i++)
                        {
                            try
                            {
                                var result = client.FromPool(_pagerClientPool).GetHome();

                                var pager = (modifier != null) ? 
                                    new ModifyPager<PlatformContent>(result, (x) => modifier != null ? modifier(x) : x) :
                                    result;

                                return pager;
                            }
                            catch(Exception ex)
                            {
                                if (i == 1 || ex is ScriptCriticalException || ex is ScriptCaptchaRequiredException)
                                    throw;
                            }
                        }
                    }
                    catch (ScriptCaptchaRequiredException capEx)
                    {
                        Logger.Warning(nameof(StatePlatform), $"Captcha required: " + capEx.Message + "\n" + capEx.Url + "\n" + "Has Body: " + (capEx.Body != null).ToString());
                        _ = StateApp.HandleCaptchaException(capEx.Config, capEx);
                        throw;
                    }
                    catch(Exception ex)
                    {
                        Logger.e(nameof(StatePlatform), $"Home failed for plugin [{client.Config.Name}]: " + ex.Message, ex);
                        var errorContentType = new PlatformContentPlaceholder(client.Config, ex);
                        PlatformContentPlaceholder[] cps = new PlatformContentPlaceholder[5];
                        for (int i = 0; i < 5; i++)
                            cps[i] = errorContentType;
                        return new AdhocPager<PlatformContent>((i) =>
                        {
                            return cps.ToArray();
                        }, cps.ToArray());
                    }
                    throw new InvalidProgramException();
                },
                (client, task) => new PlatformContentPlaceholder(client.Config), Math.Min(40, Math.Max(15, requiredSize?.Invoke() ?? 20)));
        }

        // Settings that plugins use to choose where their Shorts are shown. Plugins apply the ones for Home and search themselves.
        public const string SETTING_SHORTS_SUBSCRIPTIONS = "showShortsSubscriptions";
        public const string SETTING_SHORTS_FEED = "showShortsFeed";

        /// <summary>
        /// Plugins without the setting have it on.
        /// </summary>
        public static bool IsShortsSettingOn(GrayjayPlugin client, string setting)
        {
            string? value = null;
            client.Descriptor?.GetSettingsWithDefaults().TryGetValue(setting, out value);
            return !bool.TryParse(value, out var isOn) || isOn;
        }

        // Some plugins use their Home as the Shorts feed, which has normal videos.
        private static bool HasShorts(GrayjayPlugin client)
            => (bool)client.RawEvaluate("typeof source.getShorts === 'function' && source.getShorts !== source.getHome");
        public static bool HasShortsFeed(GrayjayPlugin client)
            => IsShortsSettingOn(client, SETTING_SHORTS_FEED) && HasShorts(client);

        /// <summary>
        /// Combines the Shorts feeds of the enabled plugins that have one, starting with the first that loads.
        /// Throws only when there are no Shorts because of an error.
        /// With the url of a Short, only its plugin is used, which can return Shorts related to it.
        /// </summary>
        public static IPager<PlatformContent> GetShorts(string? url = null)
        {
            var errors = new ConcurrentQueue<Exception>();
            var clients = url == null ? GetEnabledClients() : [GetContentClient(url)];
            var pagers = clients
                .Select(client => Task.Run(() =>
                {
                    try
                    {
                        return GetClientShorts(client, url);
                    }
                    catch (Exception ex)
                    {
                        Logger.e(nameof(StatePlatform), $"Shorts failed for plugin [{client.Config.Name}]: " + ex.Message, ex);
                        if (ex is ScriptCaptchaRequiredException capEx)
                            _ = StateApp.HandleCaptchaException(capEx.Config, capEx);
                        errors.Enqueue(ex);
                        return null;
                    }
                }))
                .ToList();

            var pager = new ReadyDistributionPager<PlatformContent>(pagers);
            if (pager.GetResults().Length == 0 && errors.TryPeek(out var error))
                throw error;
            return pager;
        }
        // Shorts feeds can omit the author, which the engine requires to be defined. The viewer gets it from the video details.
        private const string SHORTS_FEED_SCRIPT = """
            ((url) => {
                const fillAuthors = (pager) => {
                    for (const item of pager?.results ?? [])
                        if (item && item.author === undefined)
                            item.author = null;
                };
                const wrap = (pager) => {
                    const nextPage = pager.nextPage;
                    pager.nextPage = function () {
                        const next = nextPage.call(this);
                        fillAuthors(this);
                        return next && next !== this ? wrap(next) : next;
                    };
                    fillAuthors(pager);
                    return pager;
                };
                const pager = source.getShorts(url);
                return pager ? wrap(pager) : null;
            })
            """;
        private static IPager<PlatformContent> GetClientShorts(GrayjayPlugin baseClient, string? url)
        {
            // The engine has no getShorts, so it's called directly.
            if (!(url == null ? HasShortsFeed(baseClient) : HasShorts(baseClient)))
                return null;

            var client = baseClient.FromPool(_pagerClientPool);
            client.EnsureEnabled();
            var pager = client.EvaluateRawObject($"{SHORTS_FEED_SCRIPT}({System.Text.Json.JsonSerializer.Serialize(url)})", true);
            return pager != null ? new V8Pager<PlatformContent>(client, pager, (content) => { content.ID.PluginID = client.Config.ID; }) : null;
        }


        public static PlatformChannel GetChannel(string url)
            => GetChannelClient(url)
                .FromPool(_pagerClientPool)
                .GetChannel(url);

        public static IPager<PlatformContent> GetChannelContent(string url)
        {
            var client = GetChannelClientOrNull(url);
            if (url == null)
                throw new ArgumentException($"No plugin to load channel [{url}]");
            var results =  GetChannelContent(client, url, false);
            return results;
        }
        public static IPager<PlatformContent> SearchChannelContent(string url, string query)
        {
            var client = GetChannelClientOrNull(url);
            if (url == null)
                throw new ArgumentException($"No plugin to search channel [{url}]");
            return client.FromPool(_channelClientPool).SearchChannelContents(url, query);
        }
        public static IPager<PlatformContent> GetChannelPlaylists(string url)
        {
            var client = GetChannelClientOrNull(url);
            if (client == null)
                throw new ArgumentException($"No plugin to load channel playlists [{url}]");
            return client.FromPool(_channelClientPool).getChannelPlaylists(url) ?? new EmptyPager<PlatformContent>();
        }
        public static bool CanGetChannelShorts(string url)
            => GetChannelClientOrNull(url)?.GetChannelCapabilities().HasType(TYPE_SHORTS) ?? false;
        public static IPager<PlatformContent> GetChannelShorts(string url)
        {
            var client = GetChannelClientOrNull(url);
            if (client == null)
                throw new ArgumentException($"No plugin to load channel shorts [{url}]");
            return GetChannelContent(client, url, TYPE_SHORTS, ResultCapabilities.ORDER_CHONOLOGICAL);
        }
        public static IPager<PlatformContent> GetChannelContent(GrayjayPlugin client, string url = null, string type = null, string order = null)
        {
            return client.FromPool(_channelClientPool)
                .GetChannelContents(url, type, order);
        }
        public static IPager<PlatformContent> GetChannelContent(GrayjayPlugin baseClient, string channelUrl, bool isSubscriptionOptimized = false)
        {
            var clientCapabilities = baseClient.GetChannelCapabilities();
            GrayjayPlugin client;

            client = baseClient.FromPool(_channelClientPool);

            DateTime? lastStream = null;

            IPager<PlatformContent> pagerResult;

            if (!clientCapabilities.HasType(ResultCapabilities.TYPE_MIXED) && (
                    clientCapabilities.HasType(ResultCapabilities.TYPE_VIDEOS) || 
                    clientCapabilities.HasType(ResultCapabilities.TYPE_STREAMS) || 
                    clientCapabilities.HasType(ResultCapabilities.TYPE_LIVE) || 
                    clientCapabilities.HasType(ResultCapabilities.TYPE_POSTS)
                ))
            {
                var toQuery = new List<string>();
                if (clientCapabilities.HasType(ResultCapabilities.TYPE_VIDEOS))
                    toQuery.Add(ResultCapabilities.TYPE_VIDEOS);
                if (clientCapabilities.HasType(ResultCapabilities.TYPE_STREAMS))
                    toQuery.Add(ResultCapabilities.TYPE_STREAMS);
                if (clientCapabilities.HasType(ResultCapabilities.TYPE_LIVE))
                    toQuery.Add(ResultCapabilities.TYPE_LIVE);
                if (clientCapabilities.HasType(ResultCapabilities.TYPE_POSTS))
                    toQuery.Add(ResultCapabilities.TYPE_POSTS);

                if (isSubscriptionOptimized)
                {
                    var optSub = StateSubscriptions.GetSubscription(channelUrl);
                    if (optSub != null)
                    {
                        if (!optSub.ShouldFetchStreams())
                        {
                            Logger.i(TAG, $"Subscription [{optSub.Channel.Name}:{channelUrl}] Last livestream > 7 days, skipping live streams [{(int)DateTime.Now.Subtract(optSub.LastLiveStream).TotalDays} days ago]");
                            toQuery.Remove(ResultCapabilities.TYPE_LIVE);
                        }
                    }
                }

                var pagers = toQuery
                    .AsParallel()
                    .Select(type =>
                    {
                        var results = client.GetChannelContents(channelUrl, type, ResultCapabilities.ORDER_CHONOLOGICAL);

                        switch (type)
                        {
                            case ResultCapabilities.TYPE_STREAMS:
                                var streamResults = results.GetResults();
                                lastStream = streamResults.Length == 0 ? DateTime.MinValue : streamResults.First().DateTime;
                                break;
                        }

                        return results;
                    })
                    .ToList();

                var pager = new MultiChronoContentPager(pagers.ToList());
                pager.Initialize();
                pagerResult = pager;
            }
            else if(!clientCapabilities.HasType(ResultCapabilities.TYPE_MIXED) && clientCapabilities.HasType(ResultCapabilities.TYPE_VIDEOS))
            {
                pagerResult = client.GetChannelContents(channelUrl, ResultCapabilities.TYPE_VIDEOS, ResultCapabilities.ORDER_CHONOLOGICAL);
            }
            else
            {
                pagerResult = client.GetChannelContents(channelUrl, ResultCapabilities.TYPE_MIXED, ResultCapabilities.ORDER_CHONOLOGICAL);
            }

            var sub = StateSubscriptions.GetSubscription(channelUrl);

            if (sub != null)
            {
                var hasChanges = false;
                var lastVideo = pagerResult.GetResults().FirstOrDefault();

                var now = DateTime.Now;

                if (lastVideo?.DateTime != null && (int)now.Subtract(sub.LastVideo).TotalDays != (int)now.Subtract(lastVideo.DateTime).TotalDays)
                {
                    Logger.i(TAG, $"Subscription [{channelUrl}] has new last video date [{(int)now.Subtract(lastVideo.DateTime).TotalDays} Days]");
                    sub.LastVideo = lastVideo.DateTime;
                    hasChanges = true;
                }

                if (lastStream != null && (int)now.Subtract(sub.LastLiveStream).TotalDays != (int)now.Subtract(lastStream.Value).TotalDays)
                {
                    Logger.i(TAG, $"Subscription [{channelUrl}] has new last stream date [{(int)now.Subtract(lastStream.Value).TotalDays} Days]");
                    sub.LastLiveStream = lastStream ?? sub.LastLiveStream;
                    hasChanges = true;
                }
                var firstPage = pagerResult.GetResults().Where(video => video.DateTime != null && video.DateTime < now).ToList();

                if (firstPage.Count > 0)
                {
                    var newestVideoDays = now.Subtract(firstPage[0].DateTime).TotalDays;
                    var diffs = new List<int>();

                    for (var i = firstPage.Count - 1; i >= 1; i--)
                    {
                        var currentVideoDays = now.Subtract(firstPage[i].DateTime).TotalDays;
                        var nextVideoDays = now.Subtract(firstPage[i - 1].DateTime).TotalDays;

                        if (currentVideoDays != null && nextVideoDays != null)
                        {
                            var diff = nextVideoDays - currentVideoDays;
                            diffs.Add((int)diff);
                        }
                    }

                    var averageDiff = diffs.Count > 0 ? Math.Max(newestVideoDays, (int)diffs.Average()) : newestVideoDays;

                    if (sub.UploadInterval != averageDiff)
                    {
                        Logger.i(TAG, $"Subscription [{channelUrl}] has new upload interval [{averageDiff} Days]");
                        sub.UploadInterval = (int)averageDiff;
                        hasChanges = true;
                    }
                }

                //if (hasChanges)
                //    sub.Save();
            }

            return pagerResult;
        }

        public static List<PlatformContent> PeekChannelContents(GrayjayPlugin baseClient, string channelUrl, string type)
        {
            return baseClient.FromPool(_channelClientPool)
                .PeekChannelContents(channelUrl, type);
        }

        public static List<string> GetUserSubscriptions(string pluginId)
        {
            var plugin = GetEnabledClient(pluginId);
            if (plugin == null)
                return new List<string>();
            return plugin.GetUserSubscriptions();
        }
        public static List<string> GetUserPlaylists(string pluginId)
        {
            var plugin = GetEnabledClient(pluginId);
            if (plugin == null)
                return new List<string>();
            return plugin.GetUserPlaylists();
        }
        public static IPager<PlatformContent> GetUserHistory(string id)
        {
            var plugin = GetEnabledClient(id);
            if (plugin != null && plugin.IsLoggedIn)
            {
                return plugin.FromPool(_pagerClientPool)
                    .getUserHistory();
            }
            return new EmptyPager<PlatformContent>();
        }


        public static PlaybackTracker? GetPlaybackTracker(string url)
        {
            var baseClient = GetContentClientOrNull(url);
            if (baseClient?.Capabilities.HasGetPlaybackTracker != true)
                return null;
            return baseClient.FromPool(_trackerClientPool).GetPlaybackTracker(url);
        }



        //Standardization
        private static MultiRefreshPager<T> CreateDistributedLazyPager<T>(Func<GrayjayPlugin, bool> clientCondition, Func<GrayjayPlugin, IPager<T>> action, Func<GrayjayPlugin, Task, T> placeholderCreator, int pageSize = 20)
        {
            List<string> clientIdsOngoing = new List<string>();
            List<GrayjayPlugin> clients = GetEnabledClients().Where(x => clientCondition(x)).ToList();

            var pageTasks = clients
                .Select(client =>
                {
                    return (client, StateApp.ThreadPool.Run(() =>
                    {
                        lock (clientIdsOngoing)
                            clientIdsOngoing.Add(client.Config.ID);
                        return action(client);
                    }));
                }).ToList();

            //Task.WaitAny(pageTasks.Select(x => x.Item2).ToArray());

            var finishedPagers = pageTasks.Where(x => x.Item2.IsCompleted).ToList();
            var unfinishedPagers = pageTasks.Where(x => !finishedPagers.Contains(x)).ToList();

            var pager = new RefreshDistributionContentPager<T>(
                finishedPagers.Select(x => x.Item2.Result),
                unfinishedPagers.Select(x => x.Item2),
                unfinishedPagers.Select(x => new PlaceholderPager<T>(5, () => placeholderCreator(x.client, x.Item2))),
                async (changedPager) => {
                    var result = changedPager.AsPagerResult();
                    Logger.i(TAG, $"Resolving {result.Results.Length} lazy results ({result.PagerID})");
                    await GrayjayServer.Instance.WebSocket.Broadcast(result, "PagerUpdated", changedPager.ID);
                }, pageSize);
            return pager;
        }



        //Manage clients

        private static long _clientsLockCount = 0;
        private static string _clientsLockCaller = "";
        private static T ClientsLock<T>(Func<T> act, bool log = false)
        {
            T result = default(T);
            ClientsLock(() => result = act(), log, 2);
            return result;
        }
        private static void ClientsLock(Action act, bool log = false, int level = 1)
        {
            long id = (log) ? Interlocked.Increment(ref _clientsLockCount) : 0;
            string name = (log) ? (new System.Diagnostics.StackTrace()).GetFrame(level).GetMethod().Name : null;
            if (log && Logger.WillLog(LogLevel.Debug)) Logger.d(nameof(StatePlatform), $"ClientsLock Acquiring ({id}) [{name}]");
            lock (_clientsLock)
            {
                _clientsLockCaller = name;
                if (log && Logger.WillLog(LogLevel.Debug)) Logger.d(nameof(StatePlatform), $"ClientsLock Acquired ({id}) [{name}]");
                act();
                _clientsLockCaller = "";
            }
            if (log && Logger.WillLog(LogLevel.Debug)) Logger.d(nameof(StatePlatform), $"ClientsLock Freed ({id}) [{name}]");
        }

        public static List<GrayjayPlugin> GetEnabledClients()
        {
            return ClientsLock(() =>
            {
                return _enabledClients.OrderBy(x=>_enabledClientsPersistent.IndexOf(x.ID)).ToList();
            });
        }
        public static List<GrayjayPlugin> GetDisabledClients()
        {
            return ClientsLock(() =>
            {
                return _availableClients.Where(x => !_enabledClients.Contains(x)).ToList();
            });
        }
        public static List<GrayjayPlugin> GetAvailableClients()
        {
            return ClientsLock(() =>
            {
                return _availableClients.ToList();
            });
        }

        public static GrayjayPlugin GetClient(string id)
        {
            return ClientsLock(() =>
            {
                return _availableClients.FirstOrDefault(x => x.Config.ID == id);
            });
        }
        public static GrayjayPlugin GetEnabledClient(string id)
        {
            return ClientsLock(() =>
            {
                return _enabledClients.OrderBy(x => _enabledClientsPersistent.IndexOf(x.ID)).FirstOrDefault(x => x.Config.ID == id);
            });
        }

        public static DevGrayjayPlugin GetDevClient()
        {
            return (DevGrayjayPlugin)GetClient(StateDeveloper.DEV_ID);
        }

        public static bool IsEnabled(string id)
        {
            return GetEnabledClient(id) != null;
        }

        public static GrayjayPlugin GetContentClientOrNull(string url)
        {
            GrayjayPlugin[] arr = null;
            ClientsLock(() =>
            {
                arr = _enabledClients.ToArray();
            });
            return arr?.FirstOrDefault(x => x.IsContentDetailsUrl(url));
        }
        public static GrayjayPlugin GetContentClient(string url) 
            => GetContentClientOrNull(url) ?? throw new NoPlatformClientException($"No client enabled that supports this content url ({url})");

        public static bool IsContentDetailsUrl(string url)
        {
            GrayjayPlugin[] arr = null;
            ClientsLock(() =>
            {
                arr = _enabledClients.ToArray();
            });
            return arr?.Any(x => x.IsContentDetailsUrl(url)) ?? false;
        }

        public static GrayjayPlugin GetChannelClientOrNull(string url)
        {
            Stopwatch w = Stopwatch.StartNew();
            try
            {
                GrayjayPlugin[] arr = null;
                ClientsLock(() =>
                {
                    arr = _enabledClients.ToArray();
                });
                return arr?.FirstOrDefault(x => x.IsChannelUrl(url));
            }
            finally
            {
                w.Stop();
                if (w.Elapsed.TotalMilliseconds > 100)
                    Logger.w(nameof(StatePlatform), $"GetChannelClients TOOK LONG: {w.Elapsed.TotalMilliseconds}ms");
            }
        }
        public static GrayjayPlugin GetPlaylistClientOrNull(string url)
        {
            GrayjayPlugin[] arr = null;
            ClientsLock(() =>
            {
                arr = _enabledClients.ToArray();
            });
            return arr?.FirstOrDefault(x => x.IsPlaylistUrl(url));
        }
        public static GrayjayPlugin GetChannelClient(string url)
            => GetChannelClientOrNull(url) ?? throw new NoPlatformClientException($"No client enabled that supports this content url ({url})");
        public static bool HasChannelClientFor(string url) => GetChannelClientOrNull(url) != null;

        public static async Task ReloadClient(string id, bool needReload = false)
        {
            if (needReload)
                await UpdateAvailableClient(id);
            else
            {
                if (IsEnabled(id))
                {
                    var clientsOriginal = GetEnabledClients();
                    await SelectClients(clientsOriginal.Select(x => x.ID).Where(x => x != id).Distinct().ToArray());
                    await SelectClients(clientsOriginal.Select(x => x.ID).Distinct().ToArray());
                }
            }
        }
        public static async Task EnableClient(string id, bool allowThrow = false)
        {
            Exception ex = null;
            await SelectClients((eId, exception) =>
            {
                if (id == eId)
                    ex = exception;
            }, GetEnabledClients().Select(x => x.ID).Concat(new[] { id }).Distinct().ToArray());
            if (ex != null)
                throw ex;
        }
        public static async Task DisableClient(string id)
        {
            await SelectClients(GetEnabledClients().Select(x => x.ID).Where(x => x != id).Distinct().ToArray());
        }
        public static async Task EnableClients(string[] ids)
        {
            await SelectClients(GetEnabledClients().Select(x => x.ID).Concat(ids).Distinct().ToArray());
        }
        public static void ReorderClients(string[] ids)
        {
            _enabledClientsPersistent.Save(_enabledClientsPersistent.GetCopy().OrderBy(x => Array.IndexOf(ids, x)).ToArray());
        }

        public static async Task ReEnableClient(string id, Action afterReload = null) => await ReEnableClientWithData(id, null, afterReload);
        public static async Task ReEnableClientWithData(string id, string data, Action afterReload = null)
        {
            var enabledBefore = GetEnabledClients().Select(x => x.ID).ToArray();
            if(data != null)
            {
                var client = GetClient(id);
                if (client != null)
                    client.SetReloadData(data);
            }
            await SelectClients(enabledBefore.Where(x => x != id).ToArray());
            await SelectClients(enabledBefore);
            if (afterReload != null)
                afterReload();
        }

        public static async Task HandleReloadRequired(ScriptReloadRequiredException reloadRequiredException, Action afterReload = null)
        {
            var id = reloadRequiredException.Config.ID;
            StateUI.Toast($"Reloading [{reloadRequiredException.Config.Name}] by plugin request");

            if (!string.IsNullOrEmpty(reloadRequiredException.ReloadData))
                await ReEnableClientWithData(id, reloadRequiredException.ReloadData, afterReload);
            else
                await ReEnableClient(id, afterReload);
        }

        public static Task SelectClients(Action<string, Exception> onEx, params string[] ids)
        {
            TaskCompletionSource taskResult = new TaskCompletionSource();
            StateApp.ThreadPool.Run(() =>
            {
                try
                {
                    List<GrayjayPlugin> removed;
                    ClientsLock(() =>
                    {
                        removed = _enabledClients.ToList();
                        _enabledClients.Clear();

                        foreach (var id in ids)
                        {
                            var client = GetClient(id);
                            try
                            {
                                bool isNew = false;
                                if (removed.RemoveAll(it => it == client) == 0)
                                {
                                    InitializeClient(client);
                                    isNew = true;
                                }

                                _enabledClients.Add(client);
                                if (isNew)
                                    OnSourceEnabled?.Invoke(client);
                            }
                            catch (Exception ex)
                            {
                                Logger.Error(nameof(StatePlatform), $"Plugin [{client.Config.Name}] failed to initialize", ex);
                                onEx?.Invoke(id, ex);
                            }
                        }

                        _enabledClientsPersistent.Save(ids.ToArray());

                        foreach (var oldClient in removed)
                        {
                            oldClient.Disable();
                            OnSourceDisabled?.Invoke(oldClient);
                        }
                    });
                    StateWebsocket.EnabledClientsChanged();
                    taskResult.SetResult();
                }
                catch(Exception ex)
                {
                    taskResult.SetException(ex);
                }
            });
            return taskResult.Task;
        }
        public static async Task SelectClients(params string[] ids)
        {
            await SelectClients(null, ids);
        }

        public static Task UpdateAvailableClient(string id)
        {
            TaskCompletionSource taskResult = new TaskCompletionSource();
            StateApp.ThreadPool.Run(() =>
            {
                try
                {
                    ClientsLock(() =>
                    {
                        var devPlugin = id == StateDeveloper.DEV_ID ? GetDevClient() : null;



                        var enabledClient = _enabledClients.FirstOrDefault(X => X.ID == id);
                        if (enabledClient != null)
                        {
                            enabledClient.Disable();
                            _enabledClients.Remove(enabledClient);
                            OnSourceDisabled?.Invoke(enabledClient);
                        }
                        var availableClient = _availableClients.FirstOrDefault(x => x.ID == id);
                        _availableClients.Remove(availableClient);

                        var plugin = (id != StateDeveloper.DEV_ID) ? StatePlugins.GetPlugin(id) : devPlugin.Descriptor;
                        var newClient = (id != StateDeveloper.DEV_ID) ? new GrayjayPlugin(plugin, StatePlugins.GetPluginScript(plugin.Config.ID)) : new DevGrayjayPlugin(plugin, devPlugin.OriginalID, (devPlugin?.DevScript));

                        newClient.OnLog += (a, b) => Logger.i($"Plugin [{a.Name}]", b);
                        newClient.OnToast += (a, b) => StateUI.Toast($"[{a.Name}] " + b);
                        newClient.OnScriptException += (config, ex) =>
                        {
                            if (ex is ScriptCaptchaRequiredException capEx)
                            {
                                Logger.Warning(nameof(StatePlatform), $"Captcha required: " + capEx.Message + "\n" + capEx.Url + "\n" + "Has Body: " + (capEx.Body != null).ToString(), capEx);
                                StateApp.HandleCaptchaException(config, capEx);
                            }
                        };
                        _availableClients.Add(newClient);

                        if (enabledClient != null)
                        {
                            var client = GetClient(id);
                            try
                            {
                                bool isNew = false;
                                InitializeClient(client);

                                _enabledClients.Add(client);
                                if (isNew)
                                    OnSourceEnabled?.Invoke(client);
                            }
                            catch (Exception ex)
                            {
                                Logger.Error(nameof(StatePlatform), $"Plugin [{client.Config.Name}] failed", ex);
                            }
                        }
                    });
                    StateWebsocket.EnabledClientsChanged();
                    taskResult.SetResult();
                }
                catch(Exception ex)
                {
                    taskResult.SetException(ex);
                }
            });
            return taskResult.Task;
        }

        public static Task UpdateAvailableClients(bool reloadPlugins = false)
        {
            TaskCompletionSource taskResult = new TaskCompletionSource();
            StateApp.ThreadPool.Run(async () =>
            {
                try
                {
                    if (reloadPlugins)
                    {
                        StatePlugins.ReloadPluginFile();
                    }
                    string[] enabled = null;
                    ClientsLock(() =>
                    {
                        foreach (var e in _enabledClients)
                        {
                            e.Disable();
                            OnSourceDisabled?.Invoke(e);
                        }

                        _enabledClients.Clear();
                        _availableClients.Clear();
                        _icons.Clear();

                        StatePlugins.UpdateEmbeddedPlugins();
                        StatePlugins.InstallMissingEmbeddedPlugins();

                        foreach (var plugin in StatePlugins.GetPlugins())
                        {
                            _icons[plugin.Config.ID] = StatePlugins.GetPluginIconOrNull(plugin.Config.ID) ??
                                                      (plugin.Config.AbsoluteIconUrl);

                            //TODO: script
                            var client = new GrayjayPlugin(plugin, StatePlugins.GetPluginScript(plugin.Config.ID));
                            client.OnBusyCallStart += (a, b) => 
                                Logger.w(nameof(StatePlatform), $"Plugin [{a.Name}] {b}() Started (On Main)");
                            client.OnBusyCallEnd += (a, b, c) => 
                                Logger.w(nameof(StatePlatform), $"Plugin [{a.Name}] {b}() Ended [{c}ms] (On Main)");
                            client.OnLog += (a, b) => Logger.v($"Plugin [{a.Name}]", b);
                            client.OnToast += (a, b) => StateUI.Toast($"[{a.Name}] " + b);
                            client.OnScriptException += (config, ex) =>
                            {
                                if (ex is ScriptCaptchaRequiredException capEx)
                                {
                                    Logger.Warning(nameof(StatePlatform), $"Captcha required: " + capEx.Message + "\n" + capEx.Url + "\n" + "Has Body: " + (capEx.Body != null).ToString(), capEx);
                                    StateApp.HandleCaptchaException(config, capEx);
                                }
                            };
                            //TODO: Captcha
                            _availableClients.Add(client);
                        }

                        if (_availableClients.DistinctBy(it => it.Config.ID).Count() < _availableClients.Count)
                        {
                            throw new InvalidOperationException("Attempted to add 2 clients with the same ID");
                        }

                        enabled = _enabledClientsPersistent.GetCopy()
                            .Where(x => _availableClients.Any(y => y.ID == x))
                            .ToArray();

                        if (enabled.Length == 0)
                            StatePlugins.GetEmbeddedSourcesDefault()
                                .Where(id => _availableClients.Any(it => it.Config.ID == id))
                                .ToArray();

                    });
                    await SelectClients(enabled);

                    _didStartup = true;
                    OnSourcesAvailableChanged?.Invoke(false);
                    taskResult.SetResult();
                }
                catch(Exception ex)
                {
                    taskResult.SetException(ex);
                }
            });
            return taskResult.Task;
        }


        public static Task WaitForStartup()
        {
            if (_didStartup)
                return Task.CompletedTask;
            var waitTask = new TaskCompletionSource<bool>();
            Action<bool> handler = null;
            handler = (val) =>
            {
                OnSourcesAvailableChanged -= handler;
                waitTask.SetResult(true);
            };
            OnSourcesAvailableChanged += handler;
            return waitTask.Task;
        }
    }
}
