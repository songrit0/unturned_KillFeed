using System.Xml.Serialization;
using Rocket.API;

namespace KillFeed
{
    /// <summary>
    /// RocketMod serializes this to Plugins/KillFeed/KillFeed.configuration.xml.
    /// Root element is &lt;KillFeed&gt;.
    ///
    /// One plugin, several Discord log feeds. Every feed has its own optional webhook URL; if it is
    /// left empty the shared <see cref="WebhookUrl"/> is used as a fallback. Set a feed's webhook to
    /// a dedicated Discord channel to keep kills / chat / commands / status / errors separated.
    /// </summary>
    [XmlRoot("KillFeed")]
    public sealed class KillFeedConfiguration : IRocketPluginConfiguration
    {
        // --- Shared / Discord identity ---
        public bool Enabled;
        public string WebhookUrl;        // fallback webhook used by any feed whose own URL is empty
        public string BotUsername;       // username shown for kill posts
        public string BotAvatarUrl;
        public string ServerName;        // label shown in server-status / footer text
        // Discord relative-time stamp appended to every line, e.g. <t:UNIX:R> -> "1 minute ago".
        // Styles: R relative, f short date+time, F long, t short time, T long time, d date, D long date.
        // Left empty in an older config => defaults to "R" (no config regen needed).
        public string TimestampStyle;

        // --- Kill feed ---
        public bool ReportPvP;
        public bool ReportPvE;
        public bool ReportEnvironment;
        public bool IgnoreSuicide;
        public bool ShowWeapon;
        public bool ShowDistance;
        public bool ShowHeadshot;
        public bool ShowCauseEmoji;
        public string EmbedColor;        // kill embed color, hex e.g. "E74C3C"
        public string KillWebhookUrl;    // optional dedicated channel
        // Weapon thumbnail for PvP kill embeds, looked up from MySQL table sv_items (id -> image_url).
        // e.g. "Server=127.0.0.1;Database=mydb;Uid=user;Pwd=pass;". Empty = no image.
        public string ItemImageDbConnectionString;

        // --- Kill map levels (each empty = that level off) ---
        // Level 1 = the plain embed above (KillWebhookUrl). Levels 2/3 attach a map image.
        public string Kill2WebhookUrl;      // level 2: map + red zone circle (no exact spot)
        public string Kill3WebhookUrl;      // level 3: map + killer(green)/victim(red) dots + line, /tpkill
        public string MapImagePath;         // chart image: local path (relative = plugin folder) or http(s) URL;
                                            // png/jpg native, webp converted via ImageSharp; URLs cached to chart_cache.png
        public string MapCornerBottomLeft;  // "x,z" world coords of the chart corners
        public string MapCornerBottomRight;
        public string MapCornerTopLeft;
        public string MapCornerTopRight;
        public int Level2MinCircleRadius;   // meters - zone circle never smaller than this

        // --- Server status (open / close) ---
        public bool LogServerStatus;
        public string ServerStatusWebhookUrl;
        public string ServerStartColor;  // hex, green
        public string ServerStopColor;   // hex, grey

        // --- Admin commands typed ---
        public bool LogAdminCommands;
        public string CommandWebhookUrl;
        public string CommandColor;      // hex, orange

        // --- Player chat ---
        public bool LogChat;
        public string ChatWebhookUrl;
        public string ChatColor;         // hex, blue

        // --- Errors / exceptions ---
        public bool LogErrors;
        public string ErrorWebhookUrl;
        public string ErrorColor;        // hex, dark red
        public int ErrorDedupeSeconds;   // suppress an identical error site for this many seconds
        public int ErrorMaxPerMinute;    // hard cap on error posts per minute (anti-flood)

        public void LoadDefaults()
        {
            // Shared
            Enabled = true;
            WebhookUrl = "";             // <-- paste a Discord webhook URL here (fallback for all feeds)
            BotUsername = "Kill Feed";
            BotAvatarUrl = "";
            ServerName = "Unturned Server";
            TimestampStyle = "R";        // relative ("1 minute ago")

            // Kills
            ReportPvP = true;
            ReportPvE = true;
            ReportEnvironment = true;
            IgnoreSuicide = false;
            ShowWeapon = true;
            ShowDistance = true;
            ShowHeadshot = true;
            ShowCauseEmoji = true;
            EmbedColor = "E74C3C";       // red
            KillWebhookUrl = "";
            ItemImageDbConnectionString = "";

            // Kill map levels
            Kill2WebhookUrl = "";
            Kill3WebhookUrl = "";
            MapImagePath = "https://meowpow.shop/assets/map/chart.webp";
            MapCornerBottomLeft = "-1438.7,-1343.2";
            MapCornerBottomRight = "2463.3,-1343.3";
            MapCornerTopLeft = "-1426.9,4095.0";
            MapCornerTopRight = "2463.4,4095.0";
            Level2MinCircleRadius = 650;

            // Server status
            LogServerStatus = true;
            ServerStatusWebhookUrl = "";
            ServerStartColor = "2ECC71"; // green
            ServerStopColor = "95A5A6";  // grey

            // Admin commands
            LogAdminCommands = true;
            CommandWebhookUrl = "";
            CommandColor = "E67E22";     // orange

            // Chat
            LogChat = true;
            ChatWebhookUrl = "";
            ChatColor = "3498DB";        // blue

            // Errors
            LogErrors = true;
            ErrorWebhookUrl = "";
            ErrorColor = "8B0000";       // dark red
            ErrorDedupeSeconds = 30;     // same error site at most once per 30s
            ErrorMaxPerMinute = 15;      // never post more than 15 errors/min
        }
    }
}
