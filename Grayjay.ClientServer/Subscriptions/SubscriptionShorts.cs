using Grayjay.ClientServer.States;
using Grayjay.Desktop.POC.Port.States;
using Grayjay.Engine;
using Grayjay.Engine.Models.Capabilities;
using Grayjay.Engine.Models.Feed;

using Logger = Grayjay.Desktop.POC.Logger;

namespace Grayjay.ClientServer.Subscriptions
{
    /// <summary>
    /// Shorts of subscribed channels, from plugins that can list them. They stay out of StateCache, because everything in there shows up in the videos feed.
    /// </summary>
    public static class SubscriptionShorts
    {
        private const int CONCURRENCY = 6;

        private static readonly object _lock = new object();
        private static readonly Dictionary<string, List<PlatformVideo>> _channelShorts = new Dictionary<string, List<PlatformVideo>>();
        private static readonly HashSet<string> _outdatedChannels = new HashSet<string>();

        public static bool IsSupported(IEnumerable<Subscription> subs) => GetSupported(subs).Any();
        public static bool IsSupported(GrayjayPlugin client)
            => StatePlatform.IsShortsSettingOn(client, StatePlatform.SETTING_SHORTS_SUBSCRIPTIONS)
                && (CanPeek(client) || client.GetChannelCapabilities().HasType(StatePlatform.TYPE_SHORTS));

        /// <summary>
        /// Returns the Shorts newest first. Channels are requested once, and again only after updated is set.
        /// That applies to every channel, but the ones not in subs are requested when they are next needed.
        /// </summary>
        public static List<PlatformVideo> GetShorts(IEnumerable<Subscription> subs, bool updated)
        {
            var supported = GetSupported(subs).ToList();

            // Held while requesting, so simultaneous loads don't request the same channels twice.
            lock (_lock)
            {
                if (updated)
                    _outdatedChannels.UnionWith(_channelShorts.Keys);

                var requested = supported
                    .Where(x => !_channelShorts.ContainsKey(x.Sub.Channel.Url) || _outdatedChannels.Contains(x.Sub.Channel.Url))
                    .AsParallel()
                    .WithDegreeOfParallelism(CONCURRENCY)
                    .Select(x => (x.Sub.Channel.Url, Shorts: RequestShorts(x.Sub, x.Client)))
                    .ToList();
                foreach (var (url, shorts) in requested)
                {
                    // A failed channel keeps what it had, and isn't requested again until the next update.
                    if (shorts != null || !_channelShorts.ContainsKey(url))
                        _channelShorts[url] = shorts ?? new List<PlatformVideo>();
                    _outdatedChannels.Remove(url);
                }

                return supported
                    .SelectMany(x => _channelShorts[x.Sub.Channel.Url])
                    .DistinctBy(x => x.Url)
                    .OrderByDescending(x => x.DateTime)
                    .ToList();
            }
        }

        private static IEnumerable<(Subscription Sub, GrayjayPlugin Client)> GetSupported(IEnumerable<Subscription> subs)
        {
            var supportedClients = new Dictionary<GrayjayPlugin, bool>();
            foreach (var sub in subs)
            {
                var client = StatePlatform.GetChannelClientOrNull(sub.Channel.Url);
                if (client == null)
                    continue;
                if (!supportedClients.TryGetValue(client, out var isSupported))
                    supportedClients[client] = isSupported = IsSupported(client);
                if (isSupported)
                    yield return (sub, client);
            }
        }

        private static bool CanPeek(GrayjayPlugin client) => client.GetPeekChannelTypes().Contains(StatePlatform.TYPE_SHORTS);

        private static List<PlatformVideo>? RequestShorts(Subscription sub, GrayjayPlugin client)
        {
            try
            {
                // Peeking is lighter on the platform, but few plugins can.
                IEnumerable<PlatformContent> contents = CanPeek(client)
                    ? StatePlatform.PeekChannelContents(client, sub.Channel.Url, StatePlatform.TYPE_SHORTS)
                    : StatePlatform.GetChannelContent(client, sub.Channel.Url, StatePlatform.TYPE_SHORTS, ResultCapabilities.ORDER_CHONOLOGICAL).GetResults();
                var shorts = contents.OfType<PlatformVideo>().ToList();
                foreach (var item in shorts)
                {
                    item.Metadata = new Dictionary<string, object>(item.Metadata) { ["isShort"] = true };
                    item.ID.PluginID = client.Config.ID;
                    if (item.Author != null && string.IsNullOrEmpty(item.Author.Thumbnail))
                        item.Author.Thumbnail = sub.Channel.Thumbnail;
                }
                return shorts;
            }
            catch (Exception ex)
            {
                Logger.e(nameof(SubscriptionShorts), $"Shorts of [{sub.Channel.Name}] failed", ex);
                return null;
            }
        }
    }
}
