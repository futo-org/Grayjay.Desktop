using Grayjay.ClientServer.States;
using Grayjay.Desktop.POC;
using Grayjay.Engine;
using Grayjay.Engine.Setting;
using Microsoft.AspNetCore.Authentication.Cookies;

namespace Grayjay.ClientServer.Settings
{
    public class GrayjaySettings : SettingsInstanced<GrayjaySettings>
    {
        public override string FileName => "settings.json";



        //[SettingsField("Language", SettingsField.DROPDOWN, "", 0)]
        public LanguageSettings Language { get; set; } = new LanguageSettings();
        public class LanguageSettings
        {
            public int AppLanguage { get; set; } = 0;
        }

        //Home
        public HomeSettings Home { get; set; } = new HomeSettings();
        public class HomeSettings
        {
            //[SettingsField("Preview Feed Items", SettingsField.TOGGLE, "When the preview feedstyle is used, if items should auto-preview when scrolling over them", 6)]
            //public bool PreviewFeedItems { get; set; } = true;

            public bool ProgressBar { get; set; } = true;

        }

        //Search
        [SettingsField("Search", "group", "", 2)]
        public SearchSettings Search { get; set; } = new SearchSettings();
        public class SearchSettings
        {
            [SettingsField("Search history", SettingsField.TOGGLE, "Disable to stop recording of new search history entries", 3)]
            [SettingsAdvanced]
            public bool SearchHistory { get; set; } = true;

            //[SettingsField("Preview Feed Items", SettingsField.TOGGLE, "When the preview feedstyle is used, if items should automatically preview.", 5)]
            //public bool PreviewFeedItems { get; set; } = true;

            public bool ProgressBar { get; set; } = true;
        }

        public ChannelSettings Channel { get; set; } = new ChannelSettings();
        public class ChannelSettings
        {
            public bool ProgressBar { get; set; } = true;
        }

        [SettingsField("Subscriptions", "group", "Configure how your subscriptions works and feels", 4)]
        public SubscriptionsSettings Subscriptions { get; set; } = new SubscriptionsSettings();
        public class SubscriptionsSettings
        {
            [SettingsField("Show Subscriptions Group", SettingsField.TOGGLE, "If subscription groups should be shown above your subscriptions", 5)]
            public bool ShowSubscriptionGroups { get; set; } = true;

            [SettingsField("Use Subscriptions Exchange (Experimental)", SettingsField.TOGGLE, "Uses a centralized crowd-sourced server to significantly reduce the required requests, in exchange you submit your subscriptions to the server", 6)]
            public bool UseSubscriptionExchange { get; set; } = false;

            //[SettingsField("Preview Feed Items", SettingsField.TOGGLE, "When the preview feedstyle is used, if items should automatically preview", 6)]
            //public bool PreviewFeedItems { get; set; } = true;

            [SettingsField("Progress Bar", SettingsField.TOGGLE, "If a historical progress bar should be shown", 7)]
            [SettingsAdvanced]
            public bool ProgressBar { get; set; } = true;

            //[SettingsField("Fetch on app boot", SettingsField.TOGGLE, "Shortly after opening the app, start fetching subscriptions", 8)]
            //public bool FetchOnAppBoot { get; set; } = true;

            //[SettingsField("Fetch on tab open", SettingsField.TOGGLE, "Fetch new results when the tab is opened (if no results are present)", 9)]
            //public bool FetchOnTabOpen { get; set; } = true;


            /*
            [SettingsField("Background Update", SettingsField.DROPDOWN, "Experimental background update for subscriptions cache", 10, "background_update")]
            [SettingsDropdownOptions("")]
            public int SubscriptionsBackgroundUpdateInterval { get; set; } = 0;

            public int GetSubscriptionsBackgroundIntervalMinutes()
            {
                return SubscriptionsBackgroundUpdateInterval switch
                {
                    0 => 0,
                    1 => 15,
                    2 => 60,
                    3 => 60 * 3,
                    4 => 60 * 6,
                    5 => 60 * 12,
                    6 => 60 * 24,
                    _ => 0
                };
            }
            */

            //[SettingsField("Subscription concurrency", SettingsField.DROPDOWN, "Specify how many threads are used to fetch channels", 11)]
            //[SettingsDropdownOptions("2", "4", "8", "12", "16", "20", "30")]
            //public int SubscriptionConcurrency { get; set; } = 6;
            public int GetSubscriptionConcurrency()
            {
                var SubscriptionConcurrency = 6;
                return ThreadIndexToCount(SubscriptionConcurrency) * 2;
            }

            [SettingsField("Show Watch Metrics", SettingsField.TOGGLE, "Shows the watch time and views of each creator in the creators tab", 12)]
            public bool ShowWatchMetrics { get; set; } = false;

            //[SettingsField("Track Playtime Locally", SettingsField.TOGGLE, "Locally track playtime of subscriptions, used for subscriptions.", 13)]
            //public bool AllowPlaytimeTracking { get; set; } = true;

            //[SettingsField("Always Reload From Cache", SettingsField.TOGGLE, "This is not recommended, but possible workaround for subscription issues", 14)]
            //public bool AlwaysReloadFromCache { get; set; } = false;


            [SettingsField("Peek Channel Contents", SettingsField.TOGGLE, "Peek channel contents if supported by plugin of rate-limited calls, may increase subscription reload time", 16)]
            public bool PeekChannelContents { get; set; } = true;
        }

        [SettingsField("Player", "group", "Change behavior of the player", 5)]
        public PlaybackSettings Playback { get; set; } = new PlaybackSettings();
        public class PlaybackSettings
        {
            [SettingsField("Primary Language", SettingsField.DROPDOWN, "", -1)]
            // Same order and codes as Android's audio_languages array and Settings.getPrimaryLanguage.
            [SettingsDropdownOptions("English", "Spanish", "German", "French", "Japanese", "Korean", "Thai", "Vietnamese", "Indonesian", "Hindi", "Arabic", "Turkish", "Russian", "Portuguese", "Chinese", "Italian")]
            public int PrimaryLanguage { get; set; } = 0;

            public string GetPrimaryLanguage()
            {
                return PrimaryLanguage switch
                {
                    0 => "en",
                    1 => "es",
                    2 => "de",
                    3 => "fr",
                    4 => "ja",
                    5 => "ko",
                    6 => "th",
                    7 => "vi",
                    8 => "id",
                    9 => "hi",
                    10 => "ar",
                    11 => "tr",
                    12 => "ru",
                    13 => "pt",
                    14 => "zh",
                    15 => "it",
                    _ => null
                };
            }

            [SettingsField("Prefer Original Audio", SettingsField.TOGGLE, "Specify if original audio (eg. non-AI generated audio) is preferred over the selected language.", 0)]
            public bool PreferOriginalAudio { get; set; } = true;

            [SettingsField("Default Playback Speed", SettingsField.DROPDOWN, "", 1)]
            [SettingsDropdownOptions("0.25", "0.5", "0.75", "1.0", "1.25", "1.5", "1.75", "2.0", "2.25")]
            public int DefaultPlaybackSpeed { get; set; } = 3;

            public float GetDefaultPlaybackSpeed()
            {
                return DefaultPlaybackSpeed switch
                {
                    0 => 0.25f,
                    1 => 0.5f,
                    2 => 0.75f,
                    3 => 1.0f,
                    4 => 1.25f,
                    5 => 1.5f,
                    6 => 1.75f,
                    7 => 2.0f,
                    8 => 2.25f,
                    _ => 1.0f
                };
            }

            [SettingsField("Preferred Quality", SettingsField.DROPDOWN, "Default quality for watching a video", 2)]
            [SettingsDropdownOptions("Automatic (1080p)", "2160p", "1440p", "1080p", "720p", "480p", "360p", "240p", "144p")]
            public int PreferredQuality { get; set; } = 0;
            public int GetPreferredQualityHeight() => QualityIndexToHeight(PreferredQuality);
            public int GetPreferredQualityPixelCount()
            {
                int height = QualityIndexToHeight(PreferredQuality);
                return (int)(height * (16 / (double)9)) * height;
            }


            /*
            [SettingsField("Preferred Preview Quality", SettingsField.DROPDOWN, "Default qaulity while previewing a video in a feed", 4)]
            [SettingsDropdownOptions("Automatic", "2160p", "1440p", "1080p", "720p", "480p", "360p", "240p", "144p")]
            public int PreferredPreviewQuality { get; set; } = 5;

            
            [SettingsField("Resume After Preview", SettingsField.DROPDOWN, "When watching a video in preview mode, resume at the position when opening the video.", 7)]
            [SettingsDropdownOptions("Start at Beginning", "Resume after 10s", "Always Resume")]
            public int ResumeAfterPreview { get; set; } = 1;

            public bool ShouldResumePreview(long previewedPosition)
            {
                if (ResumeAfterPreview == 2)
                    return true;
                if (ResumeAfterPreview == 1 && previewedPosition > 10)
                    return true;
                return false;
            }*/


            [SettingsField("Live Chat Webview", SettingsField.TOGGLE, "Use the live chat web window when available over the native window", 9)]
            public bool UseLiveChatWindow { get; set; } = true;

            [SettingsField("Native UMP Playback", SettingsField.TOGGLE, "Allow plugins to provide native UMP (SABR) streams. Plugins may need a reload after changing this.", 10)]
            public bool NativeUmp { get; set; } = true;

            [SettingsField("Warm Up Widevine at Startup", SettingsField.TOGGLE, "Start the installed Widevine playback helper at app startup to reduce the delay before playing protected videos. Uses additional memory. Requires restart", 11)]
            [SettingsAdvanced]
            public bool WarmupWidevineOnStartup { get; set; } = false;

            [SettingsField("Restart after Connectivity Loss", SettingsField.DROPDOWN, "Restart playback when gaining connectivity after a loss", 12)]
            [SettingsDropdownOptions("Never", "Within 10 seconds of loss", "Within 30 seconds of loss", "Within 5 minutes of loss", "Always")]
            public int ConnectivityLossRestart { get; set; } = 3;

            //[SettingsField("Hide Known Broken Livechats", SettingsField.TOGGLE, "Some live chats are known to have compatibility issues with desktop, this setting disables those (Recommended)", 7)]
            //public bool HideBrokenLivechats { get; set; } = true;
        }

        [SettingsField("Shorts", "group", "Configure how Shorts are shown and played", 6)]
        public ShortsSettings Shorts { get; set; } = new ShortsSettings();
        public class ShortsSettings
        {
            [SettingsField("Home Layout", SettingsField.DROPDOWN, "", 1)]
            [SettingsDropdownOptions("Separate section", "Mixed with videos")]
            public int HomeLayout { get; set; } = 0;

            [SettingsField("Subscriptions Layout", SettingsField.DROPDOWN, "", 2)]
            [SettingsDropdownOptions("Separate section", "Mixed with videos")]
            public int SubscriptionsLayout { get; set; } = 0;

            [SettingsField("When a Short Ends", SettingsField.DROPDOWN, "", 3)]
            [SettingsDropdownOptions("Loop", "Play next", "Stop")]
            public int WhenShortEnds { get; set; } = 0;
        }

        /*
        [SettingsField("", "group", "", 6)]
        public CommentSettings Comments { get; set; } = new CommentSettings();
        public class CommentSettings
        {
            [SettingsField("Default Comment Section", SettingsField.DROPDOWN, "", 0)]
            [SettingsDropdownOptions("")]
            public int DefaultCommentSection { get; set; } = 0;

            [SettingsField("Bad Reputation Comments Fading", SettingsField.TOGGLE, "If a comment with a very bad reputation should be faded or not", 0)]
            public bool BadReputationCommentsFading { get; set; } = true;
        }
        */

        [SettingsField("Downloads", "group", "Configure downloading of videos", 7)]
        public DownloadSettings Downloads { get; set; } = new DownloadSettings();
        public class DownloadSettings
        {

            [SettingsField("Default Video Quality", SettingsField.DROPDOWN, "", 2)]
            [SettingsDropdownOptions("Automatic", "2160p", "1440p", "1080p", "720p", "480p", "360p", "240p", "144p")]
            public int PreferredVideoQuality { get; set; } = 3;


            [SettingsField("Default Audio Quality", SettingsField.DROPDOWN, "", 3)]
            [SettingsDropdownOptions("Low Bitrate", "High Bitrate")]
            public int PreferredAudioQuality { get; set; } = 1;

            //public bool IsHighBitrateDefault() => PreferredAudioQuality > 0;

            [SettingsField("Byte Range Download", SettingsField.TOGGLE, "Attempt to utilize byte ranges", 4)]
            //public bool ByteRangeDownload { get; set; } = true;

            //[SettingsField("ByteRange Concurrency", SettingsField.DROPDOWN, "Number of concurrent threads to multiple download speed", 5)]
            //[SettingsDropdownOptions("1", "2", "4", "6", "8", "10", "15")]
            //public int ByteRangeConcurrency { get; set; } = 3;


            public int GetByteRangeThreadCount()
            {
                return ThreadIndexToCount(3);//ByteRangeConcurrency);
            }
        }

        /*
        [SettingsField("Browsing", "group", "Configure browsing behavior", 8)]
        public BrowsingSettings Browsing { get; set; } = new BrowsingSettings();
        public class BrowsingSettings
        {
            [SettingsField("Enable Video Cache", SettingsField.TOGGLE, "Cache to quickly load previously fetched videos", 0)]
            public bool VideoCache { get; set; } = true;
        }*/

        [SettingsField("Casting", "group", "Configure casting", 9)]
        public CastingSettings Casting { get; set; } = new CastingSettings();
        public class CastingSettings
        {
            [SettingsField("Enabled", SettingsField.TOGGLE, "Enable casting", 0)]
            public bool Enabled { get; set; } = true;
        }
        

        [SettingsField("Logging", SettingsField.GROUP, "", 10)]
        public LoggingSettings Logging { get; set; } = new LoggingSettings();
        public class LoggingSettings
        {
            [SettingsField("Log Level", SettingsField.DROPDOWN, "", 0)]
            [SettingsDropdownOptions("None", "Error", "Warning", "Information", "Verbose", "Debug")]
            public int LogLevel { get; set; } = 2;

        }

        [SettingsField("Synchronization", "group", "Configure synchronization", 11)]
        public SynchronizationSettings Synchronization { get; set; } = new SynchronizationSettings();
        public class SynchronizationSettings
        {
            [SettingsField("Enabled", SettingsField.TOGGLE, "Enable synchronization", 0)]
            public bool Enabled { get; set; } = false;

            [SettingsField("mDNS Broadcast", SettingsField.TOGGLE, "Allow device to broadcast presence using mDNS", 1)]
            [SettingsAdvanced]
            public bool Broadcast { get; set; } = true;

            [SettingsField("mDNS Connect", SettingsField.TOGGLE, "Allow device to search for and initiate connection with known paired devices using mDNS", 2)]
            [SettingsAdvanced]
            public bool ConnectDiscovered { get; set; } = true;

            [SettingsField("Connect Last Known", SettingsField.TOGGLE, "Allow device to automatically connect to last known endpoints", 3)]
            [SettingsAdvanced]
            public bool ConnectLast { get; set; } = true;

            [SettingsField("Relay Enable", SettingsField.TOGGLE, "Allow device to use a relay for discovery/relaying connection", 4)]
            public bool DiscoverThroughRelay { get; set; } = true;

            [SettingsField("Relay Pairing", SettingsField.TOGGLE, "Allow device to be paired through the relay", 4)]
            [SettingsAdvanced]
            public bool PairThroughRelay { get; set; } = true;

            [SettingsField("Relay Connect Relayed", SettingsField.TOGGLE, "Allow device to be connected to using a relayed connection", 4)]
            [SettingsAdvanced]
            public bool ConnectThroughRelay { get; set; } = true;

            [SettingsField("Relay Connect Direct", SettingsField.TOGGLE, "Allow device to be directly connected to using relay published information", 4)]
            [SettingsAdvanced]
            public bool ConnectLocalDirectThroughRelay { get; set; } = true;

            [SettingsField("Bind Listener", SettingsField.TOGGLE, "Allow device to be directly connected to", 4)]
            [SettingsAdvanced]
            public bool LocalConnections { get; set; } = true;
        }

        [SettingsField("Notifications", "group", "Configure update notifications", 11)]
        public NotificationSettings Notifications { get; set; } = new NotificationSettings();
        public class NotificationSettings
        {
            [SettingsField("App Updates", SettingsField.TOGGLE, "Enable app update notifications", 0)]
            public bool AppUpdates { get; set; } = true;

            [SettingsField("Plugin Updates", SettingsField.TOGGLE, "Enable plugin update notifications", 0)]
            public bool PluginUpdates { get; set; } = true;
        }

        [SettingsField("Browser", SettingsField.GROUP, "Configure the embedded browser", 12)]
        public BrowserSettings Browser { get; set; } = new BrowserSettings();
        public class BrowserSettings
        {
            [SettingsField("Disable Sandbox", SettingsField.TOGGLE, "Linux only. Run the embedded browser without the Chromium sandbox. Only use this if pages crash or stay blank. Requires restart", 0)]
            [SettingsAdvanced]
            public bool DisableSandbox { get; set; } = false;
        }

        [SettingsField("Updater", SettingsField.GROUP, "", 13)]
        public UpdaterSettings Updater { get; } = new UpdaterSettings();

        public class UpdaterSettings
        {

            [SettingsField("Run Updater as Administrator", SettingsField.TOGGLE, "Runs the updater as administrator, may avoid issues for some users. (Only works for Windows)", 0)]
            public bool UpdaterAsAdmin { get; set; } = false;
        }

        [SettingsField("Info", SettingsField.GROUP, "", 14)]
        public InfoData Info { get; } = new InfoData();

        public class InfoData
        {
            [SettingsField("Version Code", SettingsField.READONLY, "", 1, "code")]
            public string versionCode { get; } = Constants.App.Version.ToString();

            [SettingsField("Version Name", SettingsField.READONLY, "", 2)]
            public string versionName { get; } = "Desktop";

            [SettingsField("Version Type", SettingsField.READONLY, "", 3)]
            public string versionType { get; } = "stable";

            [SettingsField("Updater Version", SettingsField.READONLY, "", 4)]
            public string updaterVersion { get; set; } = "Unknown";

            [SettingsField("Mode", SettingsField.READONLY, "", 9)]
            public string mode => (GrayjayServer.Instance?.ServerMode ?? false) ? "Server" : (GrayjayServer.Instance?.HeadlessMode ?? false) ? "Headless" : "UI";
        }



        private static int QualityIndexToHeight(int index)
        {
            return index switch
            {
                0 => 1080,
                1 => 2160,
                2 => 1440,
                3 => 1080,
                4 => 720,
                5 => 480,
                6 => 360,
                7 => 240,
                8 => 144,
                _ => 1080
            };
        }
        private static int ThreadIndexToCount(int index)
        {
            switch (index)
            {
                case 0: return 1;
                case 1: return 2;
                case 2: return 4;
                case 3: return 6;
                case 4: return 8;
                case 5: return 10;
                case 6: return 15;
                default: return 1;
            }
        }
    }

}
