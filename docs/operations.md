# Operating PorygonBot

Common tasks for maintainers of a running deployment. It assumes the setup in [setup.md](setup.md): the repo
cloned on the host, a `.env` next to `docker-compose.yml`, and the compose project `porygon-bot`.

Run every `docker compose` command from the repo folder (for example `cd ~/Porygon-Bot`).

| Thing | Name |
|---|---|
| Compose project | `porygon-bot` |
| Service | `bot` |
| Container | `porygon-bot-bot-1` |
| Data volume | `porygon-bot_bot-data`, mounted at `/data` |
| Database | `/data/porygonbot.db` |
| App user in the container | `app` (UID `1654`) |

## Everyday commands

| Task | Command |
|---|---|
| Is it running? | `docker compose ps` |
| Recent logs | `docker compose logs --tail 200` |
| Follow logs | `docker compose logs -f` |
| Restart (same config) | `docker compose restart` |
| Stop and remove the container (data is kept) | `docker compose down` |
| Start again | `docker compose up -d` |
| CPU and memory use | `docker stats --no-stream` |
| Disk used by Docker | `docker system df` |

`docker compose down` keeps the volume. Never add `-v` unless you mean to delete the database.

## Update to the latest code

```sh
git pull
docker compose up -d --build
docker image prune -f
docker compose logs --tail 50
```

The container applies database migrations on start. Migrations only add tables and columns, so existing data is
kept.

**Before updating to a version with attendee lists** (the "Who's going?" button), turn on **Server Members
Intent** for the bot in the Developer Portal (Bot tab → Privileged Gateway Intents). Without it the bot cannot
connect. After the update, the first sync edits every existing event post once to add the new button, and the
bot logs one `Member catch-up for guild ...` line per server each time it connects.

**After updating to a version with post cleanup**, the first sync deletes every post whose event day is over, and
edits the remaining posts once to remove the PokéData link and grey out closed RSVP buttons. From then on, a check
every 5 minutes greys out RSVP buttons soon after RSVPs close; see [events-lifecycle.md](events-lifecycle.md). Expect a burst of
`Discord event message deleted after the event` lines. No new Discord permissions are needed: the bot only deletes
its own posts. Look for `Database ready at /data/porygonbot.db` and `Discord connected as ...` in the logs.

**After updating to a version with names on posts**, the first sync edits every event post still up once to add
the Going and Interested names. Expect a burst of `Discord event message updated` lines. No new permissions are
needed.

To run the test suite on the host before deploying, without touching the running bot:

```sh
docker build --target test .
```

## Change settings or rotate the token

Edit `.env`, then recreate the container. `docker compose restart` does **not** reread `.env`.

```sh
nano .env
docker compose up -d --force-recreate
```

To rotate the Discord token: in the [Developer Portal](https://discord.com/developers/applications), open the app,
go to **Bot → Reset Token**, put the new token in `DISCORD_TOKEN`, and recreate. The old token stops working as
soon as you reset it, so the bot is offline until you recreate.

Server configuration (channel, area, event types) lives in the database, not in `.env`. Change it in Discord with
`/eventbot configure`.

## Back up the database

Stop the bot so the database file is consistent, copy it out of the volume with a throwaway container, then start
the bot again:

```sh
mkdir -p ~/backups
docker compose stop
docker run --rm -v porygon-bot_bot-data:/data -v ~/backups:/backup alpine \
  sh -c 'cp /data/porygonbot.db /backup/porygonbot-$(date +%Y%m%d-%H%M%S).db'
docker compose start
ls -lh ~/backups
```

The bot is offline for a few seconds. Copy backups off the host from your own computer:

```sh
scp azureuser@<host>:~/backups/porygonbot-*.db .
```

## Restore a backup

```sh
docker compose stop
docker run --rm -v porygon-bot_bot-data:/data -v ~/backups:/backup alpine \
  sh -c 'rm -f /data/porygonbot.db-wal /data/porygonbot.db-shm \
    && cp /backup/porygonbot-YYYYMMDD-HHMMSS.db /data/porygonbot.db \
    && chown 1654:1654 /data/porygonbot.db'
docker compose start
```

The `chown` matters: the bot runs as the non-root `app` user and cannot write a file owned by root.

## Inspect the database

The runtime image has no `sqlite3`. Read a copy with a throwaway Alpine container:

```sh
docker run --rm -it -v porygon-bot_bot-data:/data:ro alpine \
  sh -c 'apk add --no-cache sqlite >/dev/null && sqlite3 -readonly /data/porygonbot.db'
```

Then for example `.tables`, `SELECT * FROM GuildConfigurations;`, `.quit`. See [db-schemas.md](db-schemas.md) for
every table. Prefer reading while the bot is running and writing only while it is stopped.

## Migrating a host from LeagueScout

Hosts deployed before the rename used the old names. After the rename:

| | Before | After |
|---|---|---|
| Compose project | the clone's folder name, usually `leaguescout` | `porygon-bot` (pinned in `docker-compose.yml`) |
| Data volume | `<folder>_bot-data`, usually `leaguescout_bot-data` | `porygon-bot_bot-data` |
| Database file | `/data/leaguescout.db` | `/data/porygonbot.db` |

Because the project name changes, a plain `git pull && docker compose up -d --build` would **start a second bot
with an empty database next to the old one**, both using the same token. The empty one would repost every event.
Migrate like this instead.

1. Find the old project and volume names, and back up first:

   ```sh
   cd ~/LeagueScout                       # wherever the old clone is
   docker compose ls
   docker volume ls | grep bot-data
   ```

   Below, `leaguescout` and `leaguescout_bot-data` stand for what these print. Take a backup of the old database
   as in [Back up the database](#back-up-the-database), with the old volume and file names.

2. Stop and remove the old container **before** pulling, while the old compose file still names the old project:

   ```sh
   docker compose down
   ```

   If you already pulled, use `docker compose -p leaguescout down` instead.

3. Pull the new code. If the clone still points at the original upstream, switch it to this repo first:

   ```sh
   git remote -v
   git remote set-url origin https://github.com/Seattle-Top-Deckers/Porygon-Bot.git   # only if needed
   git pull
   ```

4. Build and create the new container without starting it. This also creates the new volume:

   ```sh
   docker compose up --no-start --build
   ```

5. Copy the data into the new volume and rename the database file (including any `-wal`/`-shm` files):

   ```sh
   docker run --rm -v leaguescout_bot-data:/from:ro -v porygon-bot_bot-data:/to alpine sh -c '
     cp -a /from/. /to/ &&
     for f in /to/leaguescout.db*; do [ -e "$f" ] && mv "$f" "/to/porygonbot.db${f#/to/leaguescout.db}"; done;
     chown -R 1654:1654 /to && ls -l /to'
   ```

6. In `.env`, change `DATABASE_PATH=/data/leaguescout.db` to `DATABASE_PATH=/data/porygonbot.db`.

7. Start and check:

   ```sh
   docker compose up -d
   docker compose logs -f
   ```

   The logs should show `Database ready at /data/porygonbot.db`. In Discord, `/eventbot status` should show the
   existing configuration, and no events should be reposted.

8. After a week or so of normal running, remove the old volume:

   ```sh
   docker volume rm leaguescout_bot-data
   ```

Renaming the clone folder is optional; the project name no longer depends on it.

## Azure costs and access

| Task | Command (from your own computer) |
|---|---|
| Stop billing for compute (keeps disk and IP) | `az vm deallocate -g porygon-bot-rg -n porygon-bot-vm` |
| Start again | `az vm start -g porygon-bot-rg -n porygon-bot-vm` |
| Show the public IP | `az vm show -d -g porygon-bot-rg -n porygon-bot-vm --query publicIps -o tsv` |
| Delete everything (VM, disk, IP, network) | `az group delete -n porygon-bot-rg` |

A deallocated VM still bills for its disk and static public IP. The bot starts by itself when the VM starts.
Keep a budget alert in **Cost Management → Budgets**.

If your home IP changes, SSH times out. Update the rule with your new IP:

```sh
az network nsg rule update -g porygon-bot-rg --nsg-name porygon-bot-vmNSG -n AllowSSHFromMyIP \
  --source-address-prefixes "$(curl -s https://api.ipify.org)/32"
```

## Troubleshooting

| Symptom | Likely cause | What to do |
|---|---|---|
| SSH times out | Your IP changed, or the VM is deallocated | Update the SSH rule (above), or start the VM |
| Build dies with `Killed` or exit code 137 | Out of memory while building | Add the swap file from [setup.md](setup.md#2-prepare-the-host); check `free -h` |
| Container restarts in a loop with `DISCORD_TOKEN is not set.` | `.env` missing or empty token | Fix `.env`, then `docker compose up -d --force-recreate` |
| `EVENT_SYNC_INTERVAL ... is not a valid TimeSpan` or `must be at least 00:05:00` | Bad value in `.env` | Use `hh:mm:ss`, at least `00:05:00` |
| Bot shows offline in Discord | Token reset or wrong, container stopped, or no outbound internet | `docker compose ps`, `docker compose logs --tail 200`; check the token; check the host can reach `https://discord.com` |
| Slash commands do not appear | Missing `applications.commands` scope, or global registration still propagating | Re-invite with the URL in [setup.md](setup.md#3-create-the-discord-bot). Set `DISCORD_COMMAND_GUILD_ID` for instant registration in the listed servers. If it lists servers, the server must be in the list; check the log for `Slash command registration failed for guild <id>`, which means the bot is not in that server or the ID is wrong. |
| Commands work but no events are posted | Not configured or disabled, bot cannot post in the channel, or area too small | `/eventbot status`, `/eventbot diagnostics`; check channel permissions (View Channel, Send Messages, Embed Links); widen `radius` or `lookahead_days` |
| Diagnostics show `Retrying`, or logs show HTTP 429 | PokéData is down or rate limiting | Nothing. The bot backs off (15 min up to 2 h, longer if PokéData asks) and keeps serving cached events. |
| Diagnostics show `Stale` | Several refreshes failed in a row | Check the warnings in the logs for the HTTP status. Cached events are still posted. |
| Bot never comes online after updating; logs show the gateway closing with code `4014` (disallowed intents) | **Server Members Intent** is off in the Developer Portal | Turn it on (Bot tab → Privileged Gateway Intents), then `docker compose restart` |
| Every event was posted again | The bot started with an empty database (new volume or wrong `DATABASE_PATH`) | Check `docker volume ls` and `.env`; see [Migrating a host from LeagueScout](#migrating-a-host-from-leaguescout) |
| `/event` doesn't appear for an organizer | They have neither Manage Events nor an allowed role | Allow their role: see [Choose who can add community events](setup.md#choose-who-can-add-community-events) |
| `/event add` can't tell the time zone | The server's regions span several time zones or have no cached events yet, and no address was given or found | Add `address` with a street and city |
| `/events near` says to wait | Per-user limit of one search every 30 seconds | Wait and retry |
| Old event posts are not deleted; logs show `Failed to delete Discord message ...` or `Giving up deleting Discord message ...` | The bot lost access to the channel, or was removed from the server | Restore the bot's View Channel access. After 5 failed attempts the bot stops trying; delete the post by hand. |
| Event posts stay in the previous channel after changing it | The bot cannot post in the new channel (`Failed to move event ...` in the logs), or cannot delete in the old one (`Failed to delete Discord message ... from previous channel ...`) | Give the bot View Channel, Send Messages and Embed Links in the new channel and View Channel in the old one, then run `/eventbot configure` again to sync now. After 5 failed deletes the bot posts in the new channel anyway; delete the old post by hand. |
| Disk filling up | Old images and build cache | `docker system df`, then `docker image prune -f` and `docker builder prune -f` |
