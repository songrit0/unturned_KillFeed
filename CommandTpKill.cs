using System.Collections.Generic;
using Rocket.API;
using Rocket.Unturned.Chat;
using Rocket.Unturned.Player;
using UnityEngine;

namespace KillFeed
{
    /// <summary>
    /// /tpkill [id] - teleport to the victim's position of a recent kill (level 3 embeds
    /// show the id). No id = the latest kill. Admin tool, permission killfeed.tpkill.
    /// </summary>
    public sealed class CommandTpKill : IRocketCommand
    {
        public AllowedCaller AllowedCaller { get { return AllowedCaller.Player; } }
        public string Name { get { return "tpkill"; } }
        public string Help { get { return "Teleport to a recent kill spot: /tpkill [id]"; } }
        public string Syntax { get { return "[id]"; } }
        public List<string> Aliases { get { return new List<string>(); } }
        public List<string> Permissions { get { return new List<string> { "killfeed.tpkill" }; } }

        public void Execute(IRocketPlayer caller, string[] command)
        {
            KillFeed plugin = KillFeed.Instance;
            UnturnedPlayer player = (UnturnedPlayer)caller;
            if (plugin == null)
            {
                UnturnedChat.Say(caller, "KillFeed is not loaded.", Color.red);
                return;
            }

            int id;
            if (command.Length == 0) id = plugin.LatestKillId;
            else if (!int.TryParse(command[0], out id))
            {
                UnturnedChat.Say(caller, "Usage: /tpkill [id]", Color.red);
                return;
            }

            KillFeed.KillRecord rec;
            if (id <= 0 || !plugin.TryGetKill(id, out rec))
            {
                UnturnedChat.Say(caller, "Kill #" + id + " not found (only the last 50 are kept).", Color.red);
                return;
            }

            player.Teleport(rec.VictimPos + Vector3.up, player.Rotation);
            UnturnedChat.Say(caller,
                "Teleported to kill #" + id + ": " + rec.Killer + " -> " + rec.Victim, Color.green);
        }
    }
}
