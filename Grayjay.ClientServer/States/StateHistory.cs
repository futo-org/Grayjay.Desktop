using Futo.PlatformPlayer.States;
using Grayjay.ClientServer.Controllers;
using Grayjay.ClientServer.Database.Indexes;
using Grayjay.ClientServer.Models;
using Grayjay.ClientServer.Models.History;
using Grayjay.ClientServer.Store;
using Grayjay.ClientServer.Sync;
using Grayjay.ClientServer.Sync.Models;
using Grayjay.Desktop.POC;
using Grayjay.Desktop.POC.Port.States;
using Grayjay.Engine;
using Grayjay.Engine.Models.Feed;
using Grayjay.Engine.Pagers;
using System;
using System.Collections.Concurrent;
using Logger = Grayjay.Desktop.POC.Logger;

namespace Grayjay.ClientServer.States
{
    public static class StateHistory
    {

        private static readonly ConcurrentDictionary<object, DBHistoryIndex> _historyIndex = new ConcurrentDictionary<object, DBHistoryIndex>();
        private static readonly ManagedDBStore<DBHistoryIndex, HistoryVideo> _history =
            new ManagedDBStore<DBHistoryIndex, HistoryVideo>(DBHistoryIndex.TABLE_NAME)
            .WithIndex(x=>x.Url, _historyIndex, false, true)
            .Load();

        private static readonly DictionaryStore<string, long> _remoteHistoryDatesStore = new DictionaryStore<string, long>("remoteHistoryDates", new Dictionary<string, long>())
            .Load();

        public static event Action<PlatformVideo, long> OnHistoricVideoChanged;


        public static DBHistoryIndex GetHistoryIndex(string url)
        {
            DBHistoryIndex index;
            if (_historyIndex.TryGetValue(url, out index))
                return index;
            return null;
        }
        public static long GetHistoryPosition(string url)
        {
            return GetHistoryIndex(url)?.Position ?? 0;
        }
        public static long GetHistoryDuration(string url)
        {
            var index = GetHistoryIndex(url);
            return index != null ? _history.Get(index.ID)?.Object?.Video?.Duration ?? 0 : 0;
        }

        public static bool IsHistoryWatched(string url, long duration)
        {
            return IsHistoryWatchedPercentage(GetHistoryPosition(url), (long)(duration * (decimal)0.7));
        }
        public static bool IsHistoryWatchedPercentage(long watched, long duration)
        {
            return watched > duration * 0.7;
        }

        public static void Clear()
        {
            _history.DeleteAll();
        }

        public static void ClearToday()
        {
            var today = _history.QueryGreater(nameof(DBHistoryIndex.DateTime), DateTime.Now.Subtract(DateTime.Now.TimeOfDay));
        }


        public static long UpdateHistoryPosition(PlatformVideo video, DBHistoryIndex index, bool updateExisting, long position = -1, DateTime? date = null)
        {
            position = (position < 0) ? 0 : position;
            var historyVideo = index.Object;

            var positionBefore = index.Position;
            if (updateExisting)
            {
                bool shouldUpdate = video.IsLive;
                bool wasLive = historyVideo.Video.IsLive;
                if (positionBefore < 30)
                    shouldUpdate = true;
                else if (position > 30)
                    shouldUpdate = true;

                if(shouldUpdate || wasLive)
                {
                    //Restores broken imports
                    if(video.IsLive || (video.Duration > 0 && (wasLive || historyVideo.Video.Duration <= 0)) || (!wasLive && historyVideo.Video.Author.ID.Value == null && historyVideo.Video.Duration == 0))
                        historyVideo.Video = video;

                    if (shouldUpdate)
                    {
                        index.Position = position;
                        historyVideo.Position = position;
                    }
                    historyVideo.Date = (date != null) ? date.Value : DateTime.Now;
                    try
                    {
                        _history.Update(index.ID, historyVideo);
                    }
                    catch(Exception ex)
                    {
                        Logger.e(nameof(StateHistory), $"Failed to update history for video [{historyVideo.Video.Name}]: {ex.Message}", ex);
                    }
                    OnHistoricVideoChanged?.Invoke(video, historyVideo.Position);
                }
                return positionBefore;
            }
            return positionBefore;
        }
        private static DateTime _lastHistoryBroadcast = DateTime.MinValue;
        private static string _lastHistoryBroadcastUrl = string.Empty;
        public static async void UpdateHistory(PlatformVideo video, DBHistoryIndex index, long position, long delta)
        {
            UpdateHistoryPosition(video, index, true, position);

            Desktop.POC.Logger.Info(nameof(StateHistory), $"SyncHistory sent update video '{video.Name}' (url: {video.Url}) at timestamp {position}");
            await StateSync.Instance.BroadcastJsonAsync(GJSyncOpcodes.SyncHistory, new List<HistoryVideo>()
            {
                index.Object
            });
        }


        public static List<HistoryVideo> GetRecentHistory(DateTime minDate, int max = 1000)
        {
            var pager = GetHistoryPager();
            List<HistoryVideo> videos = pager.GetResults().Where(x => x.Date > minDate).ToList();
            while (pager.HasMorePages() && videos.Count < max)
            {
                pager.NextPage();
                var newResults = pager.GetResults();
                bool foundEnd = false;
                foreach(var item in newResults)
                {
                    if (item.Date < minDate)
                    {
                        foundEnd = true;
                        break;
                    }
                    else
                        videos.Add(item);
                }
                if (foundEnd)
                    break;
            }
            return videos;
        }

        public static IPager<HistoryVideo> GetHistoryPager()
        {
            return _history.Pager(10, x=>x.Object);
        }
        public static IPager<HistoryVideo> GetHistorySearchPager(string query)
        {
            return _history.QueryLikePager(nameof(DBHistoryIndex.Name), $"%{query}%", 10, x => x.Object);
        }

        public static DBHistoryIndex GetHistoryByVideo(PlatformVideo video, bool create = false, DateTime watchDate = default(DateTime))
        {
            var existing = GetHistoryIndex(video.Url);
            DBHistoryIndex result = null;
            if(existing != null)
            {
                result = _history.Get(existing.ID);
                if(result == null)
                {
                    //History null, no tracking
                }
            }
            else if(create)
            {
                var newHistoryItem = HistoryVideo.FromVideo(video, 0, (watchDate == default(DateTime)) ? DateTime.Now : watchDate);
                var index = _history.Insert(newHistoryItem);
                result = _history.Get(index.ID);
                if(result == null)
                {
                    //History null, no tracking
                }
            }
            return result;
        }

        public static bool IsShortWatched(long playedMs, long duration)
            => playedMs >= (duration > 0 ? Math.Min(3000, duration * 700) : 3000);

        public static DBHistoryIndex GetHistoryByShort(PlatformVideo video)
        {
            video.AddMetadata("isShort", true);
            var history = GetHistoryByVideo(video, true);
            history?.Object.Video.AddMetadata("isShort", true);
            return history;
        }

        public static void RemoveHistory(string url)
        {
            var index = GetHistoryIndex(url);
            if (index != null)
                _history.Delete(index);
        }

        public static void RemoveHistoryRange(long minutesToDelete)
        {
            var now = DateTime.Now;
            var toDeleteTime = TimeSpan.FromMinutes(minutesToDelete);
            var toDelete = _history.GetAllIndexes().Where(x => minutesToDelete == -1 || (now.Subtract(x.DateTime) < toDeleteTime)).ToList();
            foreach (var item in toDelete)
                _history.Delete(item);

            _remoteHistoryDatesStore.Save(new Dictionary<string, long>());
        }


        public static PlatformVideo AddVideoMetadata(PlatformVideo video)
        {
            long watched = StateHistory.GetHistoryPosition(video.Url);
            // Some feeds, like YouTube's RSS, have no duration, which the progress needs.
            if (watched > 0 && video.Duration <= 0 && !video.IsLive)
                video.Duration = GetHistoryDuration(video.Url);
            StatePlatform.AddShortMetadata(video);
            // Replaced instead of changed, because the video can be getting saved to the cache.
            video.Metadata = new Dictionary<string, object>(video.Metadata)
            {
                ["position"] = watched,
                ["watched"] = StateHistory.IsHistoryWatchedPercentage(watched, video.Duration)
            };
            return video;
        }


        public static void SyncRemoteHistory(GrayjayPlugin plugin)
        {
            if(plugin.Capabilities.HasGetUserHistory && plugin.IsLoggedIn)
            {
                Logger.i("StateHistory", $"Syncing remote history for plugin [{plugin.Config.Name}]");

                var hist = StatePlatform.GetUserHistory(plugin.ID);
                SyncRemoteHistory(plugin.ID, hist, 100, 3);
            }
        }
        public static void SyncRemoteHistory(string pluginId, IPager<PlatformContent> videos, int maxVideos, int maxPages)
        {
            DateTime lastDate = DateTimeOffset.FromUnixTimeSeconds(Math.Max(0, _remoteHistoryDatesStore.GetValue(pluginId, 0))).DateTime;
            var maxVideosCount = (maxVideos <= 0) ? 500 : maxVideos;
            var maxPageCount = (maxPages <= 0) ? 3 : maxPages;
            bool exceededDate = false;
            try
            {
                var toSync = new List<PlatformVideo>();
                var pageCount = 0;
                var videoCount = 0;
                var isFirst = true;
                var oldestPlayback = DateTime.MaxValue;
                var newestPlayback = DateTime.MinValue;
                do
                {
                    if (!isFirst) videos.NextPage();
                    var newVideos = videos.GetResults();

                    var foundVideos = false;
                    var toSyncAddedCount = 0;
                    foreach(var content in newVideos)
                    {
                        if(content is PlatformVideo video && video.PlaybackDate != null)
                        {
                            if(video.PlaybackDate < lastDate)
                            {
                                exceededDate = true;
                                break;
                            }

                            if(video.PlaybackTime > 0)
                            {
                                toSync.Add(video);
                                toSyncAddedCount++;
                                foundVideos = true;
                                oldestPlayback = video.PlaybackDate.Value;
                                if (newestPlayback == DateTime.MinValue)
                                    newestPlayback = video.PlaybackDate.Value;
                            }
                        }
                    }

                    pageCount++;
                    videoCount += newVideos.Length;
                    isFirst = false;

                    if(!foundVideos)
                    {
                        Logger.i("StateHistory", "Found no more videos in remote history");
                        break;
                    }
                }
                while (videos.HasMorePages() && videoCount <= maxVideosCount && pageCount <= maxPageCount && !exceededDate);

                var updated = 0;
                if(oldestPlayback < DateTime.MaxValue)
                {
                    foreach(var video in toSync)
                    {
                        var hist = GetHistoryByVideo(video, true, video.PlaybackDate.Value);
                        if(hist != null && hist.Position < video.PlaybackTime)
                        {
                            Logger.i("StateHistory", $"Update history for video [{video.Name}] from remote history");
                            UpdateHistoryPosition(video, hist, true, video.PlaybackTime, video.PlaybackDate);
                            updated++;
                        }
                    }
                    if(updated > 0)
                    {
                        _remoteHistoryDatesStore.SetAndSave(pluginId, new DateTimeOffset(newestPlayback.ToUniversalTime(), TimeSpan.Zero).ToUnixTimeSeconds());
                        try
                        {
                            var client = StatePlatform.GetClient(pluginId);
                            StateUI.Toast($"Updated {updated} history from {client.Config.Name}");
                        }
                        catch (Exception ex)
                        {

                        }
                    }
                }
            }
            catch(Exception ex)
            {
                var plugin = (pluginId != StateDeveloper.DEV_ID) ? StatePlugins.GetPlugin(pluginId) : null;
                //Log
                Logger.e("StateHistory", $"Sync Remote History failed for [{plugin?.Config?.Name}] due to: {ex.Message}");
            }
        }
    }
}
