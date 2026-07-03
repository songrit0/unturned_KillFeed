// =============================================================================
//  KillFeed - Discord logging plugin for Unturned 3.x + RocketMod 4.9.3.18.
//
//  Feeds (each posts to its own optional webhook, falling back to WebhookUrl):
//    * Kills        - every player death (killer -> victim, weapon, distance, ...)
//    * Server status- server open / close
//    * Admin cmds   - slash-commands typed by admins
//    * Chat         - player chat messages
//    * Errors       - Unity errors/exceptions, de-duplicated + rate-limited
//
//  All Discord POSTs run on a background thread and never block the game loop,
//  except the server-shutdown post which is sent synchronously (short timeout)
//  so it leaves the process before it exits.
// =============================================================================

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Text;
using System.Threading;
using MySql.Data.MySqlClient;
using Rocket.Core.Plugins;
using Rocket.Unturned.Events;
using Rocket.Unturned.Player;
using SDG.Unturned;
using Steamworks;
using UnityEngine;
using Logger = Rocket.Core.Logging.Logger;

namespace KillFeed
{
    public sealed class KillFeed : RocketPlugin<KillFeedConfiguration>
    {
        public static KillFeed Instance { get; private set; }

        // Error throttle state (accessed from the Unity log callback - guard with a lock).
        private readonly Dictionary<string, DateTime> _errLastSent = new Dictionary<string, DateTime>();
        private readonly object _errLock = new object();
        private DateTime _errMinuteStart = DateTime.UtcNow;
        private int _errThisMinute;

        // item id -> image_url from MySQL sv_items. Loaded once at plugin load; /rocket reload to refresh.
        private volatile Dictionary<ushort, string> _itemImages;

        // Map chart renderer for kill levels 2/3 (null until loaded / if not configured).
        private volatile MapRender _map;

        // Recent PvP kills for /tpkill. ponytail: flat list capped at 50, oldest dropped.
        public struct KillRecord
        {
            public int Id;
            public string Killer, Victim;
            public Vector3 KillerPos, VictimPos;
        }
        private readonly List<KillRecord> _recentKills = new List<KillRecord>();
        private readonly object _killLock = new object();
        private int _killCounter;

        // Randomizes the level-2 zone circle center (main-thread use only).
        private readonly System.Random _rng = new System.Random();

        protected override void Load()
        {
            Instance = this;

            if (!Configuration.Instance.Enabled)
            {
                Logger.Log("[KillFeed] Disabled via config (Enabled=false).");
                return;
            }

            // Discord is HTTPS; Unturned's Mono runtime needs TLS 1.2 and a permissive cert callback.
            try
            {
                ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
                ServicePointManager.ServerCertificateValidationCallback = (s, c, ch, e) => true;
            }
            catch { /* best effort */ }

            KillFeedConfiguration cfg = Configuration.Instance;

            UnturnedPlayerEvents.OnPlayerDeath += OnPlayerDeath;
            if (cfg.LogChat)          ChatManager.onChatted += OnChatted;
            if (cfg.LogAdminCommands) ChatManager.onCheckPermissions += OnCheckPermissions;
            if (cfg.LogServerStatus)  Provider.onCommenceShutdown += OnCommenceShutdown;
            if (cfg.LogErrors)        Application.logMessageReceived += OnUnityLog;

            if (string.IsNullOrEmpty(cfg.WebhookUrl) &&
                string.IsNullOrEmpty(cfg.KillWebhookUrl) &&
                string.IsNullOrEmpty(cfg.ServerStatusWebhookUrl) &&
                string.IsNullOrEmpty(cfg.CommandWebhookUrl) &&
                string.IsNullOrEmpty(cfg.ChatWebhookUrl) &&
                string.IsNullOrEmpty(cfg.ErrorWebhookUrl))
            {
                Logger.LogWarning("[KillFeed] Loaded but NO webhook URL is set - nothing will be posted. Edit KillFeed.configuration.xml then /rocket reload.");
            }
            else
            {
                Logger.Log("[KillFeed] Loaded. Feeds: kills, chat, commands, status, errors.");
            }

            // Weapon images for kill embeds (background - DB may be slow/unreachable, never block load).
            if (!string.IsNullOrEmpty(cfg.ItemImageDbConnectionString))
            {
                string connStr = cfg.ItemImageDbConnectionString;
                ThreadPool.QueueUserWorkItem(delegate { LoadItemImages(connStr); });
            }

            // Map chart for kill levels 2/3 (background - decodes a large PNG).
            if (!string.IsNullOrEmpty(cfg.Kill2WebhookUrl) || !string.IsNullOrEmpty(cfg.Kill3WebhookUrl))
                ThreadPool.QueueUserWorkItem(delegate { LoadMap(cfg); });

            // Server is up.
            if (cfg.LogServerStatus)
                PostAsync(cfg.ServerStatusWebhookUrl, "Server Status",
                    "\U0001F7E2 **" + Esc(cfg.ServerName) + "** is now **ONLINE**", ParseColor(cfg.ServerStartColor, 0x2ECC71));
        }

        protected override void Unload()
        {
            UnturnedPlayerEvents.OnPlayerDeath -= OnPlayerDeath;
            ChatManager.onChatted -= OnChatted;
            ChatManager.onCheckPermissions -= OnCheckPermissions;
            Provider.onCommenceShutdown -= OnCommenceShutdown;
            Application.logMessageReceived -= OnUnityLog;
            _itemImages = null;
            Instance = null;
            Logger.Log("[KillFeed] Unloaded.");
        }

        // ---------------------------------------------------------------------
        //  Item images (MySQL sv_items: id -> image_url)
        // ---------------------------------------------------------------------
        private void LoadItemImages(string connStr)
        {
            try
            {
                var map = new Dictionary<ushort, string>();
                using (var con = new MySqlConnection(connStr))
                using (var cmd = new MySqlCommand("SELECT id, image_url FROM sv_items", con))
                {
                    con.Open();
                    using (var reader = cmd.ExecuteReader())
                    {
                        while (reader.Read())
                        {
                            ushort id;
                            if (!ushort.TryParse(Convert.ToString(reader.GetValue(0), CultureInfo.InvariantCulture), out id))
                                continue;
                            string url = reader.IsDBNull(1) ? null : reader.GetString(1);
                            if (!string.IsNullOrEmpty(url))
                                map[id] = url;
                        }
                    }
                }
                _itemImages = map;
                Logger.Log("[KillFeed] Loaded " + map.Count + " item images from sv_items.");
            }
            catch (Exception ex)
            {
                Logger.LogWarning("[KillFeed] sv_items load failed (no weapon images): " + ex.Message);
            }

            try
            {
                using (var con = new MySqlConnection(connStr))
                using (var cmd = new MySqlCommand(
                    "CREATE TABLE IF NOT EXISTS sv_kills (" +
                    "id BIGINT UNSIGNED AUTO_INCREMENT PRIMARY KEY," +
                    "is_pvp TINYINT(1) NOT NULL," +
                    "cause VARCHAR(32) NOT NULL," +
                    "killer_steam_id BIGINT UNSIGNED NULL," +
                    "killer_name VARCHAR(64) NULL," +
                    "victim_steam_id BIGINT UNSIGNED NOT NULL," +
                    "victim_name VARCHAR(64) NOT NULL," +
                    "weapon VARCHAR(64) NULL," +
                    "weapon_id SMALLINT UNSIGNED NULL," +
                    "distance FLOAT NULL," +
                    "headshot TINYINT(1) NOT NULL DEFAULT 0," +
                    "killer_x FLOAT NULL, killer_y FLOAT NULL, killer_z FLOAT NULL," +
                    "victim_x FLOAT NOT NULL, victim_y FLOAT NOT NULL, victim_z FLOAT NOT NULL," +
                    "created_at TIMESTAMP NOT NULL DEFAULT CURRENT_TIMESTAMP," +
                    "KEY idx_killer (killer_steam_id), KEY idx_victim (victim_steam_id), KEY idx_created (created_at)" +
                    ")", con))
                {
                    con.Open();
                    cmd.ExecuteNonQuery();
                }
                Logger.Log("[KillFeed] sv_kills table ready.");
            }
            catch (Exception ex)
            {
                Logger.LogWarning("[KillFeed] sv_kills table create failed (kills not saved): " + ex.Message);
            }
        }

        /// <summary>Queues an insert into sv_kills (same DB as sv_items). For the website.</summary>
        private void SaveKillToDb(bool isPvP, string cause,
            ulong killerId, string killerName, ulong victimId, string victimName,
            string weapon, ushort weaponId, float distance, bool headshot,
            Vector3 killerPos, Vector3 victimPos)
        {
            string connStr = Configuration.Instance.ItemImageDbConnectionString;
            if (string.IsNullOrEmpty(connStr)) return;

            ThreadPool.QueueUserWorkItem(delegate
            {
                try
                {
                    using (var con = new MySqlConnection(connStr))
                    using (var cmd = new MySqlCommand(
                        "INSERT INTO sv_kills (is_pvp, cause, killer_steam_id, killer_name, victim_steam_id, victim_name," +
                        " weapon, weapon_id, distance, headshot, killer_x, killer_y, killer_z, victim_x, victim_y, victim_z)" +
                        " VALUES (@pvp, @cause, @kid, @kname, @vid, @vname, @weapon, @wid, @dist, @hs, @kx, @ky, @kz, @vx, @vy, @vz)", con))
                    {
                        cmd.Parameters.AddWithValue("@pvp", isPvP);
                        cmd.Parameters.AddWithValue("@cause", cause);
                        cmd.Parameters.AddWithValue("@kid", isPvP ? (object)killerId : DBNull.Value);
                        cmd.Parameters.AddWithValue("@kname", (object)killerName ?? DBNull.Value);
                        cmd.Parameters.AddWithValue("@vid", victimId);
                        cmd.Parameters.AddWithValue("@vname", victimName ?? "Unknown");
                        cmd.Parameters.AddWithValue("@weapon", (object)weapon ?? DBNull.Value);
                        cmd.Parameters.AddWithValue("@wid", weaponId > 0 ? (object)weaponId : DBNull.Value);
                        cmd.Parameters.AddWithValue("@dist", isPvP ? (object)distance : DBNull.Value);
                        cmd.Parameters.AddWithValue("@hs", headshot);
                        cmd.Parameters.AddWithValue("@kx", isPvP ? (object)killerPos.x : DBNull.Value);
                        cmd.Parameters.AddWithValue("@ky", isPvP ? (object)killerPos.y : DBNull.Value);
                        cmd.Parameters.AddWithValue("@kz", isPvP ? (object)killerPos.z : DBNull.Value);
                        cmd.Parameters.AddWithValue("@vx", victimPos.x);
                        cmd.Parameters.AddWithValue("@vy", victimPos.y);
                        cmd.Parameters.AddWithValue("@vz", victimPos.z);
                        con.Open();
                        cmd.ExecuteNonQuery();
                    }
                }
                catch (Exception ex)
                {
                    Logger.LogWarning("[KillFeed] kill db insert failed: " + ex.Message);
                }
            });
        }

        // ---------------------------------------------------------------------
        //  Server status
        // ---------------------------------------------------------------------
        private void OnCommenceShutdown()
        {
            KillFeedConfiguration cfg = Configuration.Instance;
            if (!cfg.LogServerStatus) return;

            // Synchronous: the process is about to die, a queued background POST would never send.
            string url = !string.IsNullOrEmpty(cfg.ServerStatusWebhookUrl) ? cfg.ServerStatusWebhookUrl : cfg.WebhookUrl;
            if (string.IsNullOrEmpty(url)) return;
            string json = BuildPayload("Server Status", cfg.BotAvatarUrl,
                AppendTimestamp("\U0001F534 **" + Esc(cfg.ServerName) + "** is **SHUTTING DOWN**"), ParseColor(cfg.ServerStopColor, 0x95A5A6));
            SendWebhookSync(url, json, 4000);
        }

        // ---------------------------------------------------------------------
        //  Chat
        // ---------------------------------------------------------------------
        private void OnChatted(SteamPlayer player, EChatMode mode, ref Color color, ref bool isRich, string text, ref bool isVisible)
        {
            try
            {
                KillFeedConfiguration cfg = Configuration.Instance;
                if (!cfg.LogChat || player == null || string.IsNullOrEmpty(text)) return;
                if (text.StartsWith("/")) return; // commands are handled by the command feed

                string name = SafeName(player);
                string msg = "\U0001F4AC **" + Esc(name) + "**: " + Esc(text);
                // Chat feed: posted as a plain message (no embed frame), like a normal chat line.
                PostContentAsync(cfg.ChatWebhookUrl, "Chat", msg);
            }
            catch (Exception ex) { Logger.LogWarning("[KillFeed] chat log failed: " + ex.Message); }
        }

        // ---------------------------------------------------------------------
        //  Admin commands
        // ---------------------------------------------------------------------
        private void OnCheckPermissions(SteamPlayer player, string text, ref bool shouldExecuteCommand, ref bool shouldList)
        {
            try
            {
                KillFeedConfiguration cfg = Configuration.Instance;
                if (!cfg.LogAdminCommands || player == null || string.IsNullOrEmpty(text)) return;
                if (!text.StartsWith("/")) return;     // only slash-commands
                if (!player.isAdmin) return;            // admins only

                string name = SafeName(player);
                ulong id = player.playerID.steamID.m_SteamID;
                string desc = "\U0001F6E0️ **" + Esc(name) + "** (`" + id + "`) ran:\n```" + Esc(StripTicks(text)) + "```";
                PostAsync(cfg.CommandWebhookUrl, "Admin Log", desc, ParseColor(cfg.CommandColor, 0xE67E22));
            }
            catch (Exception ex) { Logger.LogWarning("[KillFeed] command log failed: " + ex.Message); }
        }

        // ---------------------------------------------------------------------
        //  Errors (Unity log callback - may be off the main thread; no Unity API here)
        // ---------------------------------------------------------------------
        private void OnUnityLog(string condition, string stackTrace, LogType type)
        {
            if (type != LogType.Error && type != LogType.Exception && type != LogType.Assert) return;
            if (string.IsNullOrEmpty(condition)) return;
            // Never react to our own log lines - that would create a feedback loop.
            if (condition.IndexOf("KillFeed", StringComparison.OrdinalIgnoreCase) >= 0) return;

            KillFeedConfiguration cfg = Configuration.Instance;
            if (cfg == null || !cfg.LogErrors) return;

            // Group identical error sites: condition + first stack frame.
            string firstFrame = "";
            if (!string.IsNullOrEmpty(stackTrace))
            {
                int nl = stackTrace.IndexOf('\n');
                firstFrame = nl > 0 ? stackTrace.Substring(0, nl) : stackTrace;
            }
            string key = condition + "|" + firstFrame;

            DateTime now = DateTime.UtcNow;
            lock (_errLock)
            {
                // Per-minute hard cap.
                if ((now - _errMinuteStart).TotalSeconds >= 60) { _errMinuteStart = now; _errThisMinute = 0; }
                if (_errThisMinute >= Math.Max(1, cfg.ErrorMaxPerMinute)) return;

                // De-dupe identical error site within the window.
                DateTime last;
                if (_errLastSent.TryGetValue(key, out last) &&
                    (now - last).TotalSeconds < Math.Max(1, cfg.ErrorDedupeSeconds))
                    return;

                _errLastSent[key] = now;
                _errThisMinute++;
            }

            string trace = string.IsNullOrEmpty(stackTrace) ? "" : "\n```" + Esc(Truncate(StripTicks(stackTrace), 1200)) + "```";
            string desc = "⚠️ **" + type + "**: " + Esc(Truncate(condition, 400)) + trace;
            PostAsync(cfg.ErrorWebhookUrl, "Errors", desc, ParseColor(cfg.ErrorColor, 0x8B0000));
        }

        // ---------------------------------------------------------------------
        //  Death handler (runs on the game main thread)
        // ---------------------------------------------------------------------
        private void OnPlayerDeath(UnturnedPlayer player, EDeathCause cause, ELimb limb, CSteamID murderer)
        {
            try
            {
                KillFeedConfiguration cfg = Configuration.Instance;
                if (player == null) return;

                UnturnedPlayer killer = null;
                try { killer = UnturnedPlayer.FromCSteamID(murderer); } catch { }

                // PvP only if the killer resolves to a REAL, online player. FromCSteamID can return a
                // non-null wrapper for an invalid/offline id - e.g. INFECTION/ZOMBIE/BLEEDING deaths
                // carry a non-zero instigator who is offline - which previously rendered as
                // "Unknown -> victim". Requiring killer.Player != null routes those to the proper
                // environmental/PvE message instead.
                bool isPvP = killer != null && killer.Player != null
                             && murderer.m_SteamID != 0 && murderer != player.CSteamID;

                EKillKind kind = isPvP ? EKillKind.PvP
                    : (IsPvE(cause) ? EKillKind.PvE : EKillKind.Environment);

                if (kind == EKillKind.PvP && !cfg.ReportPvP) return;
                if (kind == EKillKind.PvE && !cfg.ReportPvE) return;
                if (kind == EKillKind.Environment && !cfg.ReportEnvironment) return;
                if (cause == EDeathCause.SUICIDE && cfg.IgnoreSuicide) return;

                if (kind == EKillKind.PvP)
                    PostPvPKill(cfg, killer, player, cause, limb);
                else
                    PostPvEKill(cfg, player, cause);
            }
            catch (Exception ex)
            {
                Logger.LogException(ex, "[KillFeed] OnPlayerDeath failed");
            }
        }

        private enum EKillKind { PvP, PvE, Environment }

        private static bool IsPvE(EDeathCause cause)
        {
            switch (cause)
            {
                case EDeathCause.ZOMBIE:
                case EDeathCause.ANIMAL:
                case EDeathCause.SPIT:
                case EDeathCause.SPARK:
                case EDeathCause.ACID:
                case EDeathCause.BOULDER:
                case EDeathCause.BURNER:
                    return true;
                default:
                    return false;
            }
        }

        // ---------------------------------------------------------------------
        //  Message building
        // ---------------------------------------------------------------------

        /// <summary>PvP kill: gathers names/weapon/positions, posts all configured levels, saves to DB.</summary>
        private void PostPvPKill(KillFeedConfiguration cfg, UnturnedPlayer killer, UnturnedPlayer victim,
            EDeathCause cause, ELimb limb)
        {
            string weapon = null, thumbUrl = null;
            ushort weaponId = 0;
            if (cause == EDeathCause.PUNCH)
            {
                weapon = "Fists";
            }
            else
            {
                try
                {
                    ItemAsset asset = killer.Player.equipment != null ? killer.Player.equipment.asset : null;
                    if (asset != null)
                    {
                        weapon = asset.itemName;
                        weaponId = asset.id;
                        Dictionary<ushort, string> images = _itemImages;
                        string u;
                        if (images != null && images.TryGetValue(asset.id, out u))
                            thumbUrl = u;
                    }
                }
                catch { }
            }

            bool headshot = cfg.ShowHeadshot && limb == ELimb.SKULL;
            PostKillLevels(cfg, SafeName(killer), SafeName(victim), weapon, thumbUrl, headshot,
                killer.Position, victim.Position);

            SaveKillToDb(true, cause.ToString(),
                killer.CSteamID.m_SteamID, SafeName(killer), victim.CSteamID.m_SteamID, SafeName(victim),
                weapon, weaponId, Vector3.Distance(killer.Position, victim.Position), headshot,
                killer.Position, victim.Position);
        }

        /// <summary>PvE / environment death: same fields layout as PvP - Killer is the cause, and the
        /// cause emoji (Twemoji PNG) fills the thumbnail slot where PvP shows the weapon image.
        /// Level 1 webhook only, and saved to DB.</summary>
        private void PostPvEKill(KillFeedConfiguration cfg, UnturnedPlayer victim, EDeathCause cause)
        {
            string thumb = cfg.ShowCauseEmoji ? EmojiImageUrl(EmojiFor(cause)) : null;
            var fields = new List<string>(2);
            fields.Add(Field("Killer", CauseNoun(cause), false));
            fields.Add(Field("Victim", "\U0001F62D " + SafeName(victim), false));
            string json = BuildKillJson(cfg, ParseColor(cfg.EmbedColor, 0xE74C3C),
                string.Join(",", fields.ToArray()), thumb, false);

            string url = !string.IsNullOrEmpty(cfg.KillWebhookUrl) ? cfg.KillWebhookUrl : cfg.WebhookUrl;
            if (!string.IsNullOrEmpty(url)) SendWebhookAsync(url, json);

            SaveKillToDb(false, cause.ToString(),
                0, CauseNoun(cause), victim.CSteamID.m_SteamID, SafeName(victim),
                null, 0, 0f, false, victim.Position, victim.Position);
        }

        /// <summary>
        /// Posts one kill to every configured level:
        ///   1 = plain fields embed (KillWebhookUrl, falls back to WebhookUrl)
        ///   2 = + map image with a red zone circle, exact spots hidden (Kill2WebhookUrl)
        ///   3 = + map image with killer/victim dots + line, coords and /tpkill (Kill3WebhookUrl)
        /// Also used by /testkillwebhooks with fabricated data.
        /// </summary>
        internal void PostKillLevels(KillFeedConfiguration cfg, string killerName, string victimName,
            string weapon, string thumbUrl, bool headshot, Vector3 killerPos, Vector3 victimPos)
        {
            float dist = Vector3.Distance(killerPos, victimPos);

            var fields = new List<string>(7);
            fields.Add(Field("Killer", "\U0001F60E " + killerName, false));
            fields.Add(Field("Victim", "\U0001F62D " + victimName, false));
            if (cfg.ShowDistance) fields.Add(Field("Distance", Mathf.RoundToInt(dist) + "m", true));
            if (cfg.ShowWeapon && !string.IsNullOrEmpty(weapon)) fields.Add(Field("Weapon", weapon, true));
            if (headshot) fields.Add(Field("Headshot", "\U0001F3AF", true));
            string fieldsJson = string.Join(",", fields.ToArray());
            int color = ParseColor(cfg.EmbedColor, 0xE74C3C);
            string weaponThumb = cfg.ShowWeapon ? thumbUrl : null;

            // Level 1 - plain embed.
            string url1 = !string.IsNullOrEmpty(cfg.KillWebhookUrl) ? cfg.KillWebhookUrl : cfg.WebhookUrl;
            if (!string.IsNullOrEmpty(url1))
                SendWebhookAsync(url1, BuildKillJson(cfg, color, fieldsJson, weaponThumb, false));

            MapRender map = _map;

            // Level 2 - zone circle, no exact position.
            if (!string.IsNullOrEmpty(cfg.Kill2WebhookUrl) && map != null)
            {
                float cx = (killerPos.x + victimPos.x) / 2f, cz = (killerPos.z + victimPos.z) / 2f;
                float radius = Math.Max(dist * 0.6f + 50f, Math.Max(50, cfg.Level2MinCircleRadius));

                // Random center offset so the circle center never betrays the real spot,
                // capped so both players still fall inside the circle.
                float maxOff = Math.Max(0f, radius - (dist / 2f + 60f));
                double ang = _rng.NextDouble() * Math.PI * 2.0;
                float off = (float)(_rng.NextDouble() * maxOff);
                cx += (float)Math.Cos(ang) * off;
                cz += (float)Math.Sin(ang) * off;
                string json = BuildKillJson(cfg, color, fieldsJson, weaponThumb, true);
                string url2 = cfg.Kill2WebhookUrl;
                ThreadPool.QueueUserWorkItem(delegate
                {
                    try { SendWebhookMultipart(url2, json, map.RenderZone(cx, cz, radius), "map.jpg"); }
                    catch (Exception ex) { Logger.LogWarning("[KillFeed] level2 map post failed: " + ex.Message); }
                });
            }

            // Level 3 - exact dots + line + /tpkill.
            if (!string.IsNullOrEmpty(cfg.Kill3WebhookUrl) && map != null)
            {
                int id = RecordKill(killerName, victimName, killerPos, victimPos);
                string extra = "," + Field("Location",
                        "\U0001F7E2 (" + Fmt(killerPos) + ")  ->  \U0001F534 (" + Fmt(victimPos) + ")", false)
                    + "," + Field("Teleport", "`/tpkill " + id + "`", true);
                string json = BuildKillJson(cfg, color, fieldsJson + extra, weaponThumb, true);
                string url3 = cfg.Kill3WebhookUrl;
                Vector3 kp = killerPos, vp = victimPos;
                ThreadPool.QueueUserWorkItem(delegate
                {
                    try { SendWebhookMultipart(url3, json, map.RenderKill(kp.x, kp.z, vp.x, vp.z), "map.jpg"); }
                    catch (Exception ex) { Logger.LogWarning("[KillFeed] level3 map post failed: " + ex.Message); }
                });
            }
        }

        private static string Fmt(Vector3 p)
        {
            return Mathf.RoundToInt(p.x) + ", " + Mathf.RoundToInt(p.y) + ", " + Mathf.RoundToInt(p.z);
        }

        /// <summary>Kill embed JSON. attachImage: embed image = attachment://map.jpg (multipart upload).</summary>
        private static string BuildKillJson(KillFeedConfiguration cfg, int color, string fieldsJson,
            string thumbUrl, bool attachImage)
        {
            StringBuilder sb = new StringBuilder(512);
            sb.Append('{');
            if (!string.IsNullOrEmpty(cfg.BotUsername))
                sb.Append("\"username\":\"").Append(Esc(cfg.BotUsername)).Append("\",");
            if (!string.IsNullOrEmpty(cfg.BotAvatarUrl))
                sb.Append("\"avatar_url\":\"").Append(Esc(cfg.BotAvatarUrl)).Append("\",");
            sb.Append("\"embeds\":[{");
            sb.Append("\"color\":").Append(color.ToString(CultureInfo.InvariantCulture));
            sb.Append(",\"fields\":[").Append(fieldsJson).Append(']');
            if (!string.IsNullOrEmpty(thumbUrl))
                sb.Append(",\"thumbnail\":{\"url\":\"").Append(Esc(thumbUrl)).Append("\"}");
            if (attachImage)
                sb.Append(",\"image\":{\"url\":\"attachment://map.jpg\"}");
            sb.Append(",\"footer\":{\"text\":\"").Append(Esc(cfg.ServerName)).Append('"');
            if (!string.IsNullOrEmpty(cfg.BotAvatarUrl))
                sb.Append(",\"icon_url\":\"").Append(Esc(cfg.BotAvatarUrl)).Append('"');
            sb.Append('}');
            sb.Append(",\"timestamp\":\"")
              .Append(DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture))
              .Append('"');
            sb.Append("}]}");
            return sb.ToString();
        }

        // ---------------------------------------------------------------------
        //  Kill records (/tpkill) + test command support
        // ---------------------------------------------------------------------
        private int RecordKill(string killerName, string victimName, Vector3 killerPos, Vector3 victimPos)
        {
            lock (_killLock)
            {
                int id = ++_killCounter;
                _recentKills.Add(new KillRecord
                {
                    Id = id, Killer = killerName, Victim = victimName,
                    KillerPos = killerPos, VictimPos = victimPos
                });
                if (_recentKills.Count > 50) _recentKills.RemoveAt(0);
                return id;
            }
        }

        public bool TryGetKill(int id, out KillRecord record)
        {
            lock (_killLock)
            {
                for (int i = _recentKills.Count - 1; i >= 0; i--)
                    if (_recentKills[i].Id == id) { record = _recentKills[i]; return true; }
            }
            record = default(KillRecord);
            return false;
        }

        public int LatestKillId { get { lock (_killLock) return _killCounter; } }

        /// <summary>/testkillwebhooks - fires a fabricated kill through every configured level.</summary>
        public string TestKillWebhooks(UnturnedPlayer caller)
        {
            KillFeedConfiguration cfg = Configuration.Instance;

            Vector3 kp = caller != null ? caller.Position : new Vector3(500f, 40f, 1300f);
            Vector3 vp = kp + new Vector3(120f, 0f, 80f);
            string killerName = (caller != null ? caller.CharacterName : "Console") + " (TEST)";

            string weapon = "Test Weapon", thumbUrl = null;
            try
            {
                ItemAsset asset = caller != null && caller.Player != null && caller.Player.equipment != null
                    ? caller.Player.equipment.asset : null;
                if (asset != null)
                {
                    weapon = asset.itemName;
                    Dictionary<ushort, string> images = _itemImages;
                    string u;
                    if (images != null && images.TryGetValue(asset.id, out u)) thumbUrl = u;
                }
            }
            catch { }

            PostKillLevels(cfg, killerName, "Test Victim", weapon, thumbUrl, true, kp, vp);

            bool l1 = !string.IsNullOrEmpty(cfg.KillWebhookUrl) || !string.IsNullOrEmpty(cfg.WebhookUrl);
            bool map = _map != null;
            return "sent: L1=" + (l1 ? "on" : "OFF")
                 + " L2=" + (!string.IsNullOrEmpty(cfg.Kill2WebhookUrl) ? (map ? "on" : "no-map") : "OFF")
                 + " L3=" + (!string.IsNullOrEmpty(cfg.Kill3WebhookUrl) ? (map ? "on" : "no-map") : "OFF");
        }

        private void LoadMap(KillFeedConfiguration cfg)
        {
            try
            {
                string path = string.IsNullOrEmpty(cfg.MapImagePath) ? "chart.png" : cfg.MapImagePath;
                bool isUrl = path.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                          || path.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
                if (!isUrl && !Path.IsPathRooted(path)) path = Path.Combine(Directory, path);
                if (!isUrl && !File.Exists(path))
                {
                    Logger.LogWarning("[KillFeed] map image not found: " + path + " - levels 2/3 disabled.");
                    return;
                }
                _map = new MapRender(path, Path.Combine(Directory, "chart_cache.png"), new[]
                {
                    cfg.MapCornerBottomLeft, cfg.MapCornerBottomRight,
                    cfg.MapCornerTopLeft, cfg.MapCornerTopRight
                }, 1600);
                Logger.Log("[KillFeed] Map chart loaded (" +
                    _map.MetersPerPixel.ToString("0.##", CultureInfo.InvariantCulture) + " m/px).");
            }
            catch (Exception ex)
            {
                Logger.LogWarning("[KillFeed] map load failed (levels 2/3 disabled): " + ex.Message);
            }
        }

        private static string Field(string name, string value, bool inline)
        {
            return "{\"name\":\"" + Esc(name) + "\",\"value\":\"" + Esc(value) + "\",\"inline\":" + (inline ? "true" : "false") + "}";
        }


        private static string SafeName(UnturnedPlayer p)
        {
            try { return p != null ? p.CharacterName : "Unknown"; }
            catch { return "Unknown"; }
        }

        private static string SafeName(SteamPlayer p)
        {
            try { return p != null ? p.playerID.characterName : "Unknown"; }
            catch { return "Unknown"; }
        }

        /// <summary>Twemoji CDN PNG (72px) for an emoji - a big emoji in the embed's thumbnail slot.</summary>
        private static string EmojiImageUrl(string emoji)
        {
            var codes = new List<string>(2);
            for (int i = 0; i < emoji.Length; )
            {
                int cp = char.ConvertToUtf32(emoji, i);
                i += char.IsSurrogatePair(emoji, i) ? 2 : 1;
                if (cp == 0xFE0F) continue; // variation selector - not part of twemoji filenames
                codes.Add(cp.ToString("x", CultureInfo.InvariantCulture));
            }
            return "https://cdn.jsdelivr.net/gh/jdecked/twemoji@15.1.0/assets/72x72/"
                + string.Join("-", codes.ToArray()) + ".png";
        }

        private static string EmojiFor(EDeathCause cause)
        {
            switch (cause)
            {
                case EDeathCause.GUN:       return "\U0001F52B";
                case EDeathCause.MELEE:     return "\U0001F52A";
                case EDeathCause.PUNCH:     return "\U0001F44A";
                case EDeathCause.ZOMBIE:    return "\U0001F9DF";
                case EDeathCause.ANIMAL:    return "\U0001F43A";
                case EDeathCause.BLEEDING:  return "\U0001FA78";
                case EDeathCause.BONES:     return "\U0001F9B4";
                case EDeathCause.FREEZING:  return "❄️";
                case EDeathCause.BURNING:   return "\U0001F525";
                case EDeathCause.FOOD:      return "\U0001F356";
                case EDeathCause.WATER:     return "\U0001F4A7";
                case EDeathCause.INFECTION: return "☣️";
                case EDeathCause.BREATH:    return "\U0001F32B️";
                case EDeathCause.ROADKILL:  return "\U0001F697";
                case EDeathCause.VEHICLE:   return "\U0001F699";
                case EDeathCause.GRENADE:
                case EDeathCause.CHARGE:
                case EDeathCause.LANDMINE:
                case EDeathCause.MISSILE:
                case EDeathCause.SPLASH:    return "\U0001F4A5";
                case EDeathCause.SENTRY:    return "\U0001F916";
                case EDeathCause.ACID:
                case EDeathCause.SPIT:      return "\U0001F9EA";
                case EDeathCause.SPARK:
                case EDeathCause.BURNER:    return "⚡";
                case EDeathCause.BOULDER:   return "\U0001FAA8";
                case EDeathCause.SHRED:     return "\U0001FA9A";
                case EDeathCause.SUICIDE:   return "\U0001F480";
                case EDeathCause.ARENA:     return "\U0001F3DF️";
                case EDeathCause.KILL:      return "⚙️";
                default:                    return "☠️";
            }
        }

        /// <summary>Short "killer" name for non-PvP deaths, shown in the Killer field.</summary>
        private static string CauseNoun(EDeathCause cause)
        {
            switch (cause)
            {
                case EDeathCause.ZOMBIE:    return "Zombie";
                case EDeathCause.ANIMAL:    return "Animal";
                case EDeathCause.BLEEDING:  return "Bleeding";
                case EDeathCause.BONES:     return "Fall Damage";
                case EDeathCause.FREEZING:  return "Freezing";
                case EDeathCause.BURNING:   return "Fire";
                case EDeathCause.FOOD:      return "Starvation";
                case EDeathCause.WATER:     return "Dehydration";
                case EDeathCause.INFECTION: return "Infection";
                case EDeathCause.BREATH:    return "Suffocation";
                case EDeathCause.ROADKILL:  return "Roadkill";
                case EDeathCause.VEHICLE:   return "Vehicle";
                case EDeathCause.GRENADE:   return "Grenade";
                case EDeathCause.LANDMINE:  return "Landmine";
                case EDeathCause.MISSILE:   return "Missile";
                case EDeathCause.CHARGE:    return "Explosive Charge";
                case EDeathCause.SPLASH:    return "Explosion";
                case EDeathCause.SENTRY:    return "Sentry";
                case EDeathCause.ACID:      return "Acid";
                case EDeathCause.SPIT:      return "Spitter";
                case EDeathCause.SPARK:     return "Electric Turret";
                case EDeathCause.BURNER:    return "Flame Turret";
                case EDeathCause.BOULDER:   return "Boulder";
                case EDeathCause.SHRED:     return "Barbed Wire";
                case EDeathCause.SUICIDE:   return "Suicide";
                case EDeathCause.ARENA:     return "Arena";
                case EDeathCause.KILL:      return "Admin";
                default:                    return cause.ToString();
            }
        }

        private static int ParseColor(string hex, int fallback)
        {
            try
            {
                if (!string.IsNullOrEmpty(hex))
                {
                    string h = hex.TrimStart('#');
                    int v;
                    if (int.TryParse(h, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out v))
                        return v & 0xFFFFFF;
                }
            }
            catch { }
            return fallback;
        }

        // ---------------------------------------------------------------------
        //  Discord payload + send
        // ---------------------------------------------------------------------
        private static string BuildPayload(string username, string avatarUrl, string description, int color, bool includeTimestamp = true)
        {
            StringBuilder sb = new StringBuilder(256);
            sb.Append('{');
            if (!string.IsNullOrEmpty(username))
                sb.Append("\"username\":\"").Append(Esc(username)).Append("\",");
            if (!string.IsNullOrEmpty(avatarUrl))
                sb.Append("\"avatar_url\":\"").Append(Esc(avatarUrl)).Append("\",");
            sb.Append("\"embeds\":[{");
            sb.Append("\"description\":\"").Append(Esc(description)).Append("\",");
            sb.Append("\"color\":").Append(color.ToString(CultureInfo.InvariantCulture));
            if (includeTimestamp)
                sb.Append(",\"timestamp\":\"")
                  .Append(DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture))
                  .Append('"');
            sb.Append("}]}");
            return sb.ToString();
        }

        /// <summary>Plain-message payload: a normal Discord chat line with no embed frame.</summary>
        private static string BuildContentPayload(string username, string avatarUrl, string content)
        {
            StringBuilder sb = new StringBuilder(128);
            sb.Append('{');
            if (!string.IsNullOrEmpty(username))
                sb.Append("\"username\":\"").Append(Esc(username)).Append("\",");
            if (!string.IsNullOrEmpty(avatarUrl))
                sb.Append("\"avatar_url\":\"").Append(Esc(avatarUrl)).Append("\",");
            sb.Append("\"content\":\"").Append(Esc(content)).Append("\",");
            // Suppress link previews / pings from chat content.
            sb.Append("\"allowed_mentions\":{\"parse\":[]}");
            sb.Append('}');
            return sb.ToString();
        }

        /// <summary>Backward-compatible: used by the /killfeedtest command. Posts to the kill feed.</summary>
        public void Post(string description)
        {
            KillFeedConfiguration cfg = Configuration.Instance;
            PostAsync(cfg.KillWebhookUrl, cfg.BotUsername, description, ParseColor(cfg.EmbedColor, 0xE74C3C));
        }

        /// <summary>Queue a Discord post. <paramref name="url"/> empty -> falls back to WebhookUrl.</summary>
        private void PostAsync(string url, string username, string description, int color, bool withTimestamp = true)
        {
            string finalUrl = !string.IsNullOrEmpty(url) ? url : Configuration.Instance.WebhookUrl;
            if (string.IsNullOrEmpty(finalUrl)) return;
            string desc = withTimestamp ? AppendTimestamp(description) : description;
            string json = BuildPayload(username, Configuration.Instance.BotAvatarUrl, desc, color, withTimestamp);
            SendWebhookAsync(finalUrl, json);
        }

        /// <summary>Queue a Discord post as a plain message (no embed frame). Empty url -> WebhookUrl.</summary>
        private void PostContentAsync(string url, string username, string content)
        {
            string finalUrl = !string.IsNullOrEmpty(url) ? url : Configuration.Instance.WebhookUrl;
            if (string.IsNullOrEmpty(finalUrl)) return;
            string json = BuildContentPayload(username, Configuration.Instance.BotAvatarUrl, content);
            SendWebhookAsync(finalUrl, json);
        }

        /// <summary>Appends a Discord relative timestamp, e.g. "\n-# &lt;t:1779618120:R&gt;" -> "1 minute ago".</summary>
        private static string AppendTimestamp(string description)
        {
            string style = "R";
            try
            {
                KillFeedConfiguration c = Instance != null ? Instance.Configuration.Instance : null;
                if (c != null && !string.IsNullOrEmpty(c.TimestampStyle)) style = c.TimestampStyle;
            }
            catch { }
            return description + "\n-# <t:" + UnixNow() + ":" + style + ">";
        }

        private static long UnixNow()
        {
            return (long)(DateTime.UtcNow - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds;
        }

        private static void SendWebhookAsync(string url, string json)
        {
            if (string.IsNullOrEmpty(url)) return;
            ThreadPool.QueueUserWorkItem(delegate
            {
                try
                {
                    HttpWebRequest req = (HttpWebRequest)WebRequest.Create(url);
                    req.Method = "POST";
                    req.ContentType = "application/json";
                    req.UserAgent = "KillFeed/2.0 (Unturned RocketMod)";
                    req.Timeout = 10000;

                    byte[] body = Encoding.UTF8.GetBytes(json);
                    req.ContentLength = body.Length;
                    using (Stream s = req.GetRequestStream())
                        s.Write(body, 0, body.Length);
                    using (req.GetResponse()) { }
                }
                catch (WebException wex)
                {
                    string detail = wex.Message;
                    try { if (wex.Response is HttpWebResponse r) detail = "HTTP " + (int)r.StatusCode + " " + r.StatusCode; }
                    catch { }
                    Logger.LogWarning("[KillFeed] webhook POST failed: " + detail);
                }
                catch (Exception ex) { Logger.LogWarning("[KillFeed] webhook error: " + ex.Message); }
            });
        }

        /// <summary>Blocking multipart POST: payload_json + one image attachment. Call off the main thread.</summary>
        private static void SendWebhookMultipart(string url, string json, byte[] image, string filename)
        {
            if (string.IsNullOrEmpty(url) || image == null) return;
            try
            {
                string boundary = "----KillFeed" + Guid.NewGuid().ToString("N");
                HttpWebRequest req = (HttpWebRequest)WebRequest.Create(url);
                req.Method = "POST";
                req.ContentType = "multipart/form-data; boundary=" + boundary;
                req.UserAgent = "KillFeed/2.0 (Unturned RocketMod)";
                req.Timeout = 15000;

                byte[] head = Encoding.UTF8.GetBytes(
                    "--" + boundary + "\r\n" +
                    "Content-Disposition: form-data; name=\"payload_json\"\r\n" +
                    "Content-Type: application/json\r\n\r\n" + json + "\r\n" +
                    "--" + boundary + "\r\n" +
                    "Content-Disposition: form-data; name=\"files[0]\"; filename=\"" + filename + "\"\r\n" +
                    "Content-Type: image/jpeg\r\n\r\n");
                byte[] tail = Encoding.UTF8.GetBytes("\r\n--" + boundary + "--\r\n");

                req.ContentLength = head.Length + image.Length + tail.Length;
                using (Stream s = req.GetRequestStream())
                {
                    s.Write(head, 0, head.Length);
                    s.Write(image, 0, image.Length);
                    s.Write(tail, 0, tail.Length);
                }
                using (req.GetResponse()) { }
            }
            catch (WebException wex)
            {
                string detail = wex.Message;
                try { if (wex.Response is HttpWebResponse r) detail = "HTTP " + (int)r.StatusCode + " " + r.StatusCode; }
                catch { }
                Logger.LogWarning("[KillFeed] webhook multipart POST failed: " + detail);
            }
        }

        /// <summary>Blocking POST for shutdown, when a background thread would never get to run.</summary>
        private static void SendWebhookSync(string url, string json, int timeoutMs)
        {
            if (string.IsNullOrEmpty(url)) return;
            try
            {
                HttpWebRequest req = (HttpWebRequest)WebRequest.Create(url);
                req.Method = "POST";
                req.ContentType = "application/json";
                req.UserAgent = "KillFeed/2.0 (Unturned RocketMod)";
                req.Timeout = timeoutMs;

                byte[] body = Encoding.UTF8.GetBytes(json);
                req.ContentLength = body.Length;
                using (Stream s = req.GetRequestStream())
                    s.Write(body, 0, body.Length);
                using (req.GetResponse()) { }
            }
            catch { /* shutting down anyway */ }
        }

        // ---------------------------------------------------------------------
        //  String helpers
        // ---------------------------------------------------------------------
        private static string StripTicks(string s)
        {
            return string.IsNullOrEmpty(s) ? s : s.Replace("```", "'''");
        }

        private static string Truncate(string s, int max)
        {
            if (string.IsNullOrEmpty(s) || s.Length <= max) return s;
            return s.Substring(0, max) + " ...";
        }

        private static string Esc(string s)
        {
            if (string.IsNullOrEmpty(s)) return string.Empty;
            StringBuilder sb = new StringBuilder(s.Length + 8);
            foreach (char c in s)
            {
                switch (c)
                {
                    case '\"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                        else sb.Append(c);
                        break;
                }
            }
            return sb.ToString();
        }
    }
}
