using System.Collections.Generic;
using Rocket.API;
using Rocket.Unturned.Chat;
using Rocket.Unturned.Player;
using UnityEngine;

namespace KillFeed
{
    /// <summary>
    /// /killfeedtest - sends a sample message to the configured webhook so you
    /// can confirm the URL works without having to die in-game.
    /// </summary>
    public sealed class CommandKillFeedTest : IRocketCommand
    {
        public AllowedCaller AllowedCaller { get { return AllowedCaller.Both; } }
        public string Name { get { return "killfeedtest"; } }
        public string Help { get { return "Send a test message to the Discord webhook."; } }
        public string Syntax { get { return ""; } }
        public List<string> Aliases { get { return new List<string> { "kftest" }; } }
        public List<string> Permissions { get { return new List<string> { "killfeed.test" }; } }

        public void Execute(IRocketPlayer caller, string[] command)
        {
            KillFeed plugin = KillFeed.Instance;
            if (plugin == null)
            {
                Reply(caller, "KillFeed is not loaded.", Color.red);
                return;
            }
            plugin.Post("🧪 **KillFeed** test message — webhook is working.");
            Reply(caller, "KillFeed: test message sent (check Discord).", Color.green);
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
