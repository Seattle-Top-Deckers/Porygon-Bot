# Setting up PorygonBot

This guide takes you from nothing to a running bot that posts League Challenges and League Cups to a Discord
channel. It works on any Linux host that can run Docker. [Azure](#example-an-azure-vm) is covered as a worked
example because that is where the Seattle Top Deckers instance runs.

For day-to-day maintenance after setup (updates, backups, troubleshooting), see [operations.md](operations.md).

## How it runs

- One container, built from this repo's `Dockerfile` and started with `docker compose`.
- The compose project is named `porygon-bot`, so the container is `porygon-bot-bot-1` and the data volume is
  `porygon-bot_bot-data`.
- The SQLite database is `/data/porygonbot.db` inside that volume. It holds server configuration, the shared event
  cache, posted messages and RSVPs.
- `restart: unless-stopped` brings the bot back after crashes and host reboots.
- The bot only makes outbound HTTPS connections: Discord, PokéData (`pokedata.ovh`) and Nominatim
  (`nominatim.openstreetmap.org`). It needs no inbound ports. Open SSH for yourself and nothing else.

## 1. Pick a host

Anything that runs Linux and Docker Engine with the Compose plugin works: a cloud VM, a home server, a Raspberry
Pi-class board with enough memory. Guidelines:

| Resource | Recommendation | Why |
|---|---|---|
| Memory | 2 GiB, plus a 2 GiB swap file | The .NET 10 SDK image used to build the bot needs more memory than the running bot. With 1 GiB, builds get killed. |
| Disk | 20–30 GiB | Docker images (SDK and runtime) plus build cache. The database itself is small. |
| Network | Outbound HTTPS | See above. No inbound ports are needed. |
| OS | Ubuntu 24.04 LTS (any recent Linux is fine) | The commands below assume Ubuntu/Debian. |

## 2. Prepare the host

SSH in, then update packages:

```sh
sudo apt update && sudo apt upgrade -y
```

Add a 2 GiB swap file so the image build does not run out of memory. Skip this if the host already has swap
(`swapon --show` prints something) or has 4 GiB or more of RAM.

```sh
sudo fallocate -l 2G /swapfile
sudo chmod 600 /swapfile
sudo mkswap /swapfile
sudo swapon /swapfile
echo '/swapfile none swap sw 0 0' | sudo tee -a /etc/fstab
```

Install Docker Engine and the Compose plugin with Docker's convenience script, and let your user run Docker
without `sudo`:

```sh
curl -fsSL https://get.docker.com | sudo sh
sudo usermod -aG docker $USER
```

Log out and SSH back in so the group change applies, then check:

```sh
docker run --rm hello-world
docker compose version
```

## 3. Create the Discord bot

Do this once per bot. Use a separate bot (and token) for local testing so you never share the production token.

1. Go to <https://discord.com/developers/applications> and click **New Application**. Give it a name.
2. On **General Information**, copy the **Application ID**.
3. On the **Bot** tab, click **Reset Token** and copy the token. You will put it in `.env` later. Treat it like a
   password; anyone with it can control the bot.
4. Under **Privileged Gateway Intents**, turn on **Server Members Intent** and save. Leave the others off. The bot
   uses the `Guilds` and `GuildMembers` intents: the members intent keeps attendee names current and tells the
   bot when someone leaves the server. If it is off, Discord refuses the connection and the bot stays offline.
   Bots in fewer than 100 servers can turn it on without Discord's review.
5. Invite the bot to your server. Replace `APP_ID` with the Application ID and open this URL:

   ```
   https://discord.com/oauth2/authorize?client_id=APP_ID&scope=bot%20applications.commands&permissions=19456
   ```

   `19456` is View Channels, Send Messages and Embed Links. The `applications.commands` scope is what lets the
   slash commands appear.
6. Create the channel the bot will post in (for example `#events`) and make sure the bot's role can view it, send
   messages and embed links there.
7. Optional, to register commands to specific servers: in Discord, turn on **User Settings → Advanced → Developer
   Mode**, then right-click each server icon and choose **Copy Server ID**. See `DISCORD_COMMAND_GUILD_ID` below.

## 4. Deploy

Clone the repo and create your `.env` from the example:

```sh
git clone https://github.com/Seattle-Top-Deckers/Porygon-Bot.git
cd Porygon-Bot
cp .env.example .env
chmod 600 .env
nano .env
```

Set these values in `.env`:

| Variable | Value | Notes |
|---|---|---|
| `DISCORD_TOKEN` | The token from step 3 | Required. The bot refuses to start without it. |
| `DATABASE_PATH` | `/data/porygonbot.db` | Keep this as is. It must be under `/data`, which is the mounted volume. |
| `EVENT_SYNC_INTERVAL` | `06:00:00` | How often cached events are posted to servers (`hh:mm:ss`, minimum `00:05:00`). It does not contact PokéData. |
| `DISCORD_COMMAND_GUILD_ID` | One or more Server IDs separated by commas, or empty | Set it to register slash commands to those servers only, which takes effect instantly, for example `123456789012345678,987654321098765432`. Leave empty to register globally; global commands can take up to an hour to appear. An entry that is not a valid ID stops the bot at startup. |

Optional PokéData tuning (for example `PokeData__RefreshInterval=12:00:00`) goes in the same file. The README's
[Environment variables](../README.md#environment-variables) section lists every setting and its default.

Build and start:

```sh
docker compose up -d --build
```

The first build takes several minutes because it restores NuGet packages and compiles the solution. Then watch the
logs:

```sh
docker compose logs -f
```

A healthy start shows, in order:

```
Database ready at /data/porygonbot.db
Discord connected as <your bot> in N guild(s)
Slash commands registered to guild <id>        (one line per ID, or: Slash commands registered globally)
```

Press `Ctrl+C` to stop following logs. The bot keeps running.

## 5. Configure your Discord server

Run these in Discord as a user with the **Manage Server** permission. Every response is visible only to you.

Point the bot at a channel and an area. Either a radius around a point:

```
/eventbot configure channel:#events latitude:47.591 longitude:-122.346 radius:50 unit:Miles enabled:True
```

or a country plus full region names, as PokéData lists them:

```
/eventbot configure channel:#events country:US regions:Washington enabled:True
```

Other options, all optional (only the ones you give are changed):

| Option | Default | Notes |
|---|---|---|
| `include_challenges` | `True` | Post League Challenges |
| `include_cups` | `True` | Post League Cups |
| `lookahead_days` | `30` | 1 to 120 days ahead |
| `radius` | | Up to 1000. `radius:0` clears the radius search and falls back to regions. |

Radius search wins when latitude, longitude and radius are all set.

Saving an enabled configuration starts a sync right away. **The first sync posts every matching upcoming event in
the look-ahead window**, so a large radius or a long `lookahead_days` can post a lot at once. Start modest.

Check it worked:

- `/eventbot status` shows the saved configuration.
- `/eventbot diagnostics` shows the PokéData cache for your area: health, last refresh and how many events match.
- `/events upcoming` lists what has been posted. Add `type:Cups`, `type:Challenges` or `type:Community` to see only one kind.
- **Who's going?** under a post, or `/events details`, lists who is Going and Interested.
- `/events add` posts a community event (see below).
- `/events edit` adds an event page, capacity or registration status to any posted event, or an entry fee and details to a PokéData event.
- `/events near location:Seattle, WA` runs a live search (limited to one per user every 30 seconds).

### Community events

`/events add`, `/events edit` and `/events cancel` let members post events that PokéData doesn't list. Everyone in the
server can use them. Members can change only the events they added, unless they have **Manage Server**. The exception is
an event's link, capacity and registration status, which anyone can set on any posted event with `/events edit`. Anyone
can also set the entry fee and details of PokéData events. The bot
itself needs no extra permissions.

Discord can't restrict these separately from the other `/events` commands. Limiting `/events` under **Server Settings →
Integrations** also hides `/events upcoming`, `mine`, `details` and `near`.

## Testing in a separate server

To try changes without touching the live community server, run a second copy of the bot against a test server:

1. Create a second Discord application and bot (step 3) and invite it only to your test server. A separate token
   keeps the test bot out of the live server entirely.
2. Run it locally or on another host with its own `.env` and its own database file, so live posts and settings
   are never changed. Set `DISCORD_COMMAND_GUILD_ID` to the test server's ID so commands appear instantly.
3. Configure the test server with `/eventbot configure` (step 5). Posting is per server, so only servers that
   have an enabled configuration get events.

One bot can also serve several servers at once with instant commands: list every Server ID, separated by commas,
in `DISCORD_COMMAND_GUILD_ID`. Servers left out of the list do not get the slash commands, but they still get
event posts if they have an enabled configuration.

## Example: an Azure VM

This is how the Seattle Top Deckers instance is hosted. It uses the [Azure CLI](https://learn.microsoft.com/cli/azure/install-azure-cli)
from your own computer; the portal works too. Names below are examples; pick your own region and names.

| Choice | Value | Why |
|---|---|---|
| Image | Ubuntu Server 24.04 LTS | Matches the commands in this guide |
| Size | `Standard_B1ms` (1 vCPU, 2 GiB) | Enough to build the .NET 10 image with the swap file |
| OS disk | 30 GiB Standard SSD | Room for Docker images and build cache |
| Public IP | Standard SKU, static | You need it for SSH. Virtual networks created after 31 March 2026 no longer get default outbound internet access, and a Standard public IP on the VM provides it. |
| Network security group | SSH from your IP only | The bot needs no inbound ports |

Sign in and create a resource group:

```sh
az login
az group create --name porygon-bot-rg --location westus2
```

Create the VM with no inbound rules, then allow SSH from your current public IP only:

```sh
az vm create \
  --resource-group porygon-bot-rg \
  --name porygon-bot-vm \
  --image Ubuntu2404 \
  --size Standard_B1ms \
  --os-disk-size-gb 30 \
  --storage-sku StandardSSD_LRS \
  --public-ip-sku Standard \
  --admin-username azureuser \
  --generate-ssh-keys \
  --nsg-rule NONE

MY_IP=$(curl -s https://api.ipify.org)
az network nsg rule create \
  --resource-group porygon-bot-rg \
  --nsg-name porygon-bot-vmNSG \
  --name AllowSSHFromMyIP \
  --priority 1000 \
  --protocol Tcp \
  --destination-port-ranges 22 \
  --source-address-prefixes "$MY_IP/32" \
  --access Allow
```

`az vm create` prints the VM's `publicIpAddress`. Connect with:

```sh
ssh azureuser@<publicIpAddress>
```

Keep the SSH private key it generated (by default `~/.ssh/id_rsa`) somewhere safe and out of the repo. Then
continue from [step 2](#2-prepare-the-host).

Set a budget alert in the Azure portal (**Cost Management → Budgets**) so an unexpected charge does not go
unnoticed. Cost controls and IP changes are covered in [operations.md](operations.md#azure-costs-and-access).
