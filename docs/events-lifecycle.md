# Event lifecycle

This doc follows one League Cup or League Challenge from the moment the bot first sees it on PokéData until its
Discord post is deleted, and explains what members can do at each stage. Events that members add by hand differ only
in how they start and change: see [Community events](#community-events). For the tables involved, see
[db-schemas.md](db-schemas.md).

## Timeline at a glance

Example: a League Cup in Seattle at 10:00 AM Pacific on Saturday. The time zone is known because the event has
coordinates.

```
 up to 30 days before   ── Found on PokéData, stored in the cache, posted to each matching server
   ...                  ── Members RSVP; the post is edited if the date, venue or other details change
 Sat 10:00 AM           ── Event starts. Drops out of /events upcoming and /events mine. RSVPs still open.
 Sat 11:00 AM           ── RSVPs close (1 hour after the start)
 Sat ~11:05 AM          ── RSVP buttons greyed out (closure check, every 5 minutes). "Who's going?" still works.
 Sun 12:00 AM           ── Event day over at the venue
 Sun 12:00–6:00 AM      ── Post deleted at the first full sync after midnight (EVENT_SYNC_INTERVAL, 6 h default)
 afterwards             ── Event, RSVPs and attendee list kept; viewable with /events details
```

Events without coordinates have no time zone, so their timings differ: see
[Events without a time zone](#events-without-a-time-zone).

## The workers

Four background loops move events through the lifecycle. Only the first one contacts PokéData.

| Worker | How often | What it does |
|---|---|---|
| `EventCacheRefreshWorker` | Checks every 5 minutes; requests a dataset from PokéData only when it is 6 hours old (plus 0–10 minutes of jitter), with backoff after failures | Updates the shared event cache. Triggers a full sync when events changed. |
| `EventSyncWorker` (full sync) | Once when the bot connects, then `EVENT_SYNC_INTERVAL` (default 6 hours) after each run ends. Also runs early after a cache refresh that changed events, and after `/eventbot configure`. Not aligned to any time of day. | 1. Deletes posts whose event day is over. 2. Edits posts that changed or whose RSVPs closed. 3. Moves posts left in another channel to the server's event channel, then posts new events. 4. Reorders posts so each channel is in date order. |
| `RsvpClosureWorker` | Every 5 minutes after the bot connects | Greys out the RSVP buttons on posts whose RSVPs just closed. Database reads only, plus one Discord edit per closed post. |
| `GuildMemberTracker` | On Discord member events, and a catch-up each time the bot connects | Keeps nicknames current; removes upcoming RSVPs of members who leave |

## 1. Discovered on PokéData

- The bot fetches League Challenges and Cups (TCG only) per **dataset**, not per server: one dataset per country
  for servers that filter by region, and one per rounded centre and radius for servers that filter by radius.
  Servers with the same settings share one request. See the README's "How PokéData is polled".
- A new event is stored in the `Events` table. If it has coordinates, the bot looks up the venue's time zone and
  converts the start to UTC. Without coordinates there is no time zone, and the start is stored as the venue's
  wall-clock time treated as UTC.
- PokéData gives no end time. The bot only knows when an event starts.

## 2. Posted to Discord

- A full sync matches cached events against each enabled server's filters: region or radius, event types (Cups,
  Challenges) and look-ahead (default 30 days). Only active events that haven't started yet match.
- Each matching event is posted once per server, in that server's event channel, and recorded in
  `GuildEventMessages`. That row is what stops the bot posting the event twice.
- The post shows the date (as a Discord timestamp, so each member sees their own time zone), the venue, the
  Going and Interested counts with names, and a link to the official Play! Pokémon page, plus any
  [registration details](#registration-details) members added. It has four buttons: 👀 Interested,
  ✅ Going, ❌ Not Going and 👥 Who's going?.
- **Order.** Each channel's posts are kept in date order: the latest event at the top and the soonest at the
  bottom, so the events coming up next are right where the channel opens. A batch of new events is posted latest
  first. Discord can only add a message at the bottom, so when a new event starts later than ones already posted,
  or an event is rescheduled, the end of the full sync moves events between the existing posts by editing them.
  Edits don't notify anyone. Only the posts whose event changes are edited, bottom first, at Discord's edit rate
  (about 5 per 5 seconds per channel), so moving 30 events takes about 30 seconds. Events with the same start keep
  their current order.
- **One channel per server.** A server's posts are only ever in its configured event channel. When
  `/eventbot configure` sets a different channel, the sync it queues deletes each post from the old channel and posts
  it again in the new one, with its current RSVPs. The bot compares each post's channel with the configured one, so
  setting the same channel again does nothing, and posts already spread over several channels are gathered into one.
  Moved posts are new messages, so links to the old ones stop working. While posting is disabled, nothing is moved.
  - If the bot can't post in the new channel, it stops at the first failure, so at most one post is missing, and
    tries again on the next sync.
  - If it can't delete a post from the old channel, that post stays there and is retried on later syncs. After 5
    attempts the event is posted in the new channel anyway and the old post has to be deleted by hand.
- **RSVPs follow the event**, not the post: they are stored per event, so moving an event to another post keeps
  its counts, names and attendee list. A post that has just been reordered rejects clicks on its old buttons with
  "The event posts are being put in date order. Please try again in a few seconds." until it is redrawn, so a
  click never lands on the wrong event. A "View post" link always points at the event's current post, but older
  links copied into chat may open a different event after a reorder.

## 3. While the event is upcoming

- **RSVPs.** Each member has one RSVP per event. Clicking another button changes it, and Not Going is how someone
  takes themselves off the lists. The counts and names on the post update straight away.
- **Names on the post.** Each status line lists up to 8 names, e.g. `✅ 3 Going: @Ash · @Brock · @Misty`. Past
  8 it adds `+N more`; "Who's going?" shows everyone. Names use the same order and mentions as "Who's going?" and
  never ping anyone.
- **Who's going.** The "Who's going?" button and `/events details` show Going, then Interested, alphabetically by
  server nickname, visible only to the person who asked. Names are mentions that never ping anyone. The
  `/events details` card shows only counts, since the full list is right below it.
- **Your events.** `/events upcoming` and `/events mine` list events that haven't started yet.
- **Changes.** When a refresh shows a change to the date, time, event type, venue, address, city, region or event
  page link, the next full sync edits the post. Other changes, such as the event name, are saved without an edit.
- **Possibly cancelled.** If a successful refresh should have listed an upcoming event but didn't, that counts as a
  miss. After 2 misses in a row the event is marked `Removed`: the post title gets "[Possibly cancelled]", a warning
  is added, and the RSVP buttons are greyed out. "Who's going?" keeps working. If the event shows up again, it
  reverts to normal on the next full sync.
- **Members who leave.** Their RSVPs to events that haven't started are deleted, and the affected posts' counts
  and names are updated.

## 4. The event starts

- The event drops out of `/events upcoming` and `/events mine`, and is no longer posted to servers that configure
  the bot after this point.
- It can no longer be marked possibly cancelled. Missing-event checks only look at upcoming events.
- RSVPs stay open for a short window after the start.

## 5. RSVPs close

- **When.** 1 hour after the start when the time zone is known, for people running late. 12 hours after the
  stored start when it isn't (see below).
- **Enforcement is exact.** Every click checks the time. A click after the cutoff is rejected with "RSVPs for this
  event are closed." and doesn't change anything.
- **Greying out the buttons.** The buttons are redrawn as disabled by whichever happens first:
  - the closure check, which runs every 5 minutes, so normally within 5 minutes of the cutoff;
  - a late click on that post, which greys it out in the same response;
  - the next full sync.
- "Who's going?" stays enabled. The post stays up for the rest of the event day so people can still check who's
  there.

## 6. The post is deleted

- **When.** At the first full sync after midnight at the venue, at the end of the event day. With the default 6-hour
  interval that is between midnight and about 6 AM. Events without a time zone wait until noon UTC the day after
  the stored date, which is after midnight in every time zone.
- **Which posts.** Every server's posts, including servers that are disabled or whose event channel has changed
  (each post remembers its own channel). Possibly cancelled events follow the same schedule.
- **What's kept.** The `GuildEventMessages` row stays, with `DeletedAt` set, and the event and its RSVPs are never
  deleted. The event is never posted again, and a deleted post is never edited.
- **Failures.**
  - If the post or its channel was already deleted by someone else, the bot just marks it deleted.
  - If the bot lost access or Discord had an error, it retries on later syncs and gives up after 5 attempts
    (`DeleteAttempts`). See the troubleshooting table in [operations.md](operations.md#troubleshooting).
- No extra Discord permissions are needed: a bot can always delete its own messages.

## 7. After the event

- `/events details` still finds the event. Type part of its name, venue or city to search past events too. The
  reply shows the event's details and its attendee list, without a "View post" link once the post is gone.
- Members who have since left the server stay on past lists, shown by their last known nickname as plain text
  instead of a mention.
- Never delete rows from `Events`. `GuildEventMessages` and `EventRsvps` cascade-delete with their event, so that
  would erase the past attendee lists.

## Community events

Members add these with `/events add` because PokéData doesn't list them. Steps 4 to 7 above apply unchanged. What
differs:

- **Posting.** The post goes up as soon as the command runs, not at the next full sync, and ignores the server's area,
  event type and look-ahead settings. It is only ever posted in the server it was added in. If Discord refuses the
  post, nothing is saved. The command then queues a full sync, which puts the channel in date order.
- **Duplicates.** Before posting, the bot looks for an upcoming, active post in the server with a similar name or venue
  on the same local date, or with the same link. If it finds one, only the member adding it sees a warning, with **Post
  anyway** and **Cancel** buttons that work for 15 minutes or until the bot restarts. Adds in one server run one at a
  time, so two people adding the same event at once also get the warning.
- **No PokéData refresh.** A refresh never changes these events and never marks them possibly cancelled.
- **Editing.** `/events edit` saves the change and redraws the post straight away, keeping RSVPs. If Discord refuses the
  edit, the next full sync redraws it. A new start must be in the future and at most a year away.
- **Cancelling.** `/events cancel` sets the status to `Cancelled`: the title gets "[Cancelled]", the card turns grey and
  the RSVP buttons are greyed out. "Who's going?" keeps working, and the post is deleted after the event day as usual.
  This can't be undone; add the event again instead.
- **Time zone.** Always known. The bot refuses an event whose time zone it can't work out.

## Registration details

Anyone can add an event page link, a player capacity and a registration status to an event with `/events edit`, from when
it is posted until its post is deleted, unless it was cancelled. On PokéData events, anyone can also add an entry fee and
free-text details.

- They are stored per server in `GuildEventMessages`, not on the shared event, so other servers don't see them and
  PokéData refreshes don't overwrite them. The exceptions are a community event's link, entry fee and
  details, which are stored on the event.
- The post is redrawn straight away, keeping RSVPs. If Discord refuses the edit, the next full sync redraws it.
- They stay with the event when its post is reordered or moved to another channel, and still show in `/events details`
  after the post is deleted.
- Nothing updates them automatically: "Accepting Registrations" stays until a member changes it.

## Events without a time zone

Events that PokéData lists without coordinates have no known time zone. Their start is stored as the venue's
wall-clock time treated as UTC, so for a US venue the stored start is several hours earlier than the real one. The
bot widens its windows to stay safe:

| Stage | Known time zone | No time zone |
|---|---|---|
| RSVPs close | 1 hour after the start | 12 hours after the stored start |
| Post deleted | First full sync after midnight at the venue | First full sync after 12:00 UTC the day after the stored date |

These events can only appear in servers that filter by region. A radius filter needs coordinates, so servers that
filter by radius never see them.
