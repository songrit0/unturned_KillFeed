# KillFeed — Unturned RocketMod Plugin

Posts **every player death** to a **Discord webhook** — killer → victim, weapon,
distance, headshot, and a cause emoji.

| | |
|---|---|
| Unturned | 3.x |
| RocketMod | 4.9.3.18 |
| Target framework | .NET Framework 4.8 |
| Dependencies | none (single DLL) |

---

## Install

1. Build (`build.cmd`) or grab `dist/KillFeed.dll`.
2. Copy to `<server>/Rocket/Plugins/KillFeed/KillFeed.dll`.
3. Start the server once → RocketMod generates `KillFeed.configuration.xml`.
4. **Paste your Discord webhook URL** into `<WebhookUrl>`, then `/rocket reload`.
5. Test without dying: `/killfeedtest` (permission `killfeed.test`).

> Create a webhook in Discord: Server Settings → Integrations → Webhooks → New Webhook → Copy URL.

---

## Configuration (`KillFeed.configuration.xml`)

```xml
<KillFeed>
  <Enabled>true</Enabled>
  <WebhookUrl></WebhookUrl>            <!-- paste Discord webhook URL here -->
  <BotUsername>Kill Feed</BotUsername>
  <BotAvatarUrl></BotAvatarUrl>
  <EmbedColor>E74C3C</EmbedColor>       <!-- hex, no # -->
  <ReportPvP>true</ReportPvP>
  <ReportPvE>true</ReportPvE>           <!-- zombies / animals -->
  <ReportEnvironment>true</ReportEnvironment>  <!-- bleed, fall, fire, vehicle, ... -->
  <IgnoreSuicide>false</IgnoreSuicide>
  <ShowWeapon>true</ShowWeapon>
  <ShowDistance>true</ShowDistance>
  <ShowHeadshot>true</ShowHeadshot>
  <ShowCauseEmoji>true</ShowCauseEmoji>
</KillFeed>
```

---

## Example output

```
🔫 PlayerA  ->  PlayerB   `Eaglefire · 84m`   🎯 Headshot
🧟 PlayerC was killed by a zombie
🔥 PlayerD burned to death
🚗 PlayerE was run over
```

---

## How it works

- Hooks `UnturnedPlayerEvents.OnPlayerDeath(victim, cause, limb, murderer)`.
- PvP = `murderer` is a real, different player; weapon from `killer.Player.equipment.asset`,
  distance from the two positions, headshot from `ELimb.SKULL`.
- PvE / environment = formatted from `EDeathCause`.
- The webhook POST runs on a **background thread** (TLS 1.2) so it never blocks
  the game; failures are logged, not thrown.

> Note: Discord rate-limits webhooks (~30 requests/min). On very high-kill
> servers some messages may be dropped under burst load.

---

## Build

This machine has the .NET runtime but no SDK, so use:
```
build.cmd
```
→ `dist/KillFeed.dll`. With a .NET SDK, `dotnet build KillFeed.csproj -c Release` works too.

MIT.
