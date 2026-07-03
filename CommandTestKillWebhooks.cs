using System.Collections.Generic;
using Rocket.API;
using Rocket.Unturned.Chat;
using Rocket.Unturned.Player;
using UnityEngine;

namespace KillFeed
{
    /// <summary>
    /// /testkillwebhooks - fires a fabricated PvP kill through every configured kill level
    /// (1 plain / 2 zone map / 3 exact map) so you can test all webhooks without dying.
    /// Uses the caller's position and equipped item.
    /// </summary>
    public sealed class CommandTestKillWebhooks : IRocketCommand
    {
        public AllowedCaller AllowedCaller { get { return AllowedCaller.Both; } }
        public string Name { get { return "testkillwebhooks"; } }
        public string Help { get { return "Send a test kill to all configured kill webhooks."; } }
        public string Syntax { get { return ""; } }
        public List<string> Aliases { get { return new List<string> { "tkw" }; } }
        public List<string> Permissions { get { return new List<string> { "killfeed.test" }; } }

        public void Execute(IRocketPlayer caller, string[] command)
        {
            KillFeed plugin = KillFeed.Instance;
            if (plugin == null)
            {
                Reply(caller, "KillFeed is not loaded.", Color.red);
                return;
            }
            string result = plugin.TestKillWebhooks(caller as UnturnedPlayer);
            Reply(caller, "KillFeed test kill " + result, Color.green);
        }

        private static void Reply(IRocketPlayer caller, string message, Color color)
        {
            if (caller is UnturnedPlayer)
                UnturnedChat.Say(caller, message, color);
            else
                Rocket.Core.Logging.Logger.Log("[KillFeed] " + message);
        }
    }
}
