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
            Instance = null;
            Logger.Log("[KillFeed] Unloaded.");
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

                string desc = BuildDescription(cfg, player, killer, isPvP, cause, limb);
                PostAsync(cfg.KillWebhookUrl, cfg.BotUsername, desc, ParseColor(cfg.EmbedColor, 0xE74C3C));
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
        private static string BuildDescription(KillFeedConfiguration cfg,
            UnturnedPlayer victim, UnturnedPlayer killer, bool isPvP, EDeathCause cause, ELimb limb)
        {
            string emoji = cfg.ShowCauseEmoji ? EmojiFor(cause) + " " : "";
            string victimName = SafeName(victim);

            if (isPvP)
            {
                string killerName = SafeName(killer);
                var extras = new List<string>();

                if (cfg.ShowWeapon)
                {
                    string weapon = WeaponOf(killer, cause);
                    if (!string.IsNullOrEmpty(weapon)) extras.Add(weapon);
                }
                if (cfg.ShowDistance && killer.Player != null && victim.Player != null)
                {
                    float d = Vector3.Distance(killer.Position, victim.Position);
                    extras.Add(Mathf.RoundToInt(d) + "m");
                }

                string line = emoji + "**" + killerName + "**  ->  **" + victimName + "**";
                if (extras.Count > 0)
                    line += "  `" + string.Join(" · ", extras.ToArray()) + "`";
                if (cfg.ShowHeadshot && limb == ELimb.SKULL)
                    line += "  \U0001F3AF **Headshot**";
                return line;
            }

            return emoji + "**" + victimName + "** " + CauseText(cause);
        }

        private static string WeaponOf(UnturnedPlayer killer, EDeathCause cause)
        {
            if (cause == EDeathCause.PUNCH) return "Fists";
            try
            {
                if (killer != null && killer.Player != null &&
                    killer.Player.equipment != null && killer.Player.equipment.asset != null)
                {
                    string n = killer.Player.equipment.asset.itemName;
                    if (!string.IsNullOrEmpty(n)) return n;
                }
            }
            catch { }
            return null;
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

        private static string CauseText(EDeathCause cause)
        {
            switch (cause)
            {
                case EDeathCause.ZOMBIE:    return "was killed by a zombie";
                case EDeathCause.ANIMAL:    return "was mauled by an animal";
                case EDeathCause.BLEEDING:  return "bled out";
                case EDeathCause.BONES:     return "died from fall damage";
                case EDeathCause.FREEZING:  return "froze to death";
                case EDeathCause.BURNING:   return "burned to death";
                case EDeathCause.FOOD:      return "starved to death";
                case EDeathCause.WATER:     return "died of thirst";
                case EDeathCause.INFECTION: return "succumbed to infection";
                case EDeathCause.BREATH:    return "suffocated";
                case EDeathCause.ROADKILL:  return "was run over";
                case EDeathCause.VEHICLE:   return "died in a vehicle";
                case EDeathCause.GRENADE:   return "was blown up";
                case EDeathCause.LANDMINE:  return "stepped on a landmine";
                case EDeathCause.MISSILE:   return "was hit by a missile";
                case EDeathCause.CHARGE:    return "was blown up";
                case EDeathCause.SPLASH:    return "died in an explosion";
                case EDeathCause.SENTRY:    return "was gunned down by a sentry";
                case EDeathCause.ACID:      return "was melted by acid";
                case EDeathCause.SPIT:      return "was killed by a spitter";
                case EDeathCause.SPARK:     return "was electrocuted";
                case EDeathCause.BURNER:    return "was incinerated";
                case EDeathCause.BOULDER:   return "was crushed by a boulder";
                case EDeathCause.SHRED:     return "was shredded";
                case EDeathCause.SUICIDE:   return "committed suicide";
                case EDeathCause.ARENA:     return "died in the arena";
                case EDeathCause.KILL:      return "was removed by an admin";
                default:                    return "died";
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
