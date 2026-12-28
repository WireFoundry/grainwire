# Guarantees

What GrainWire promises about ordering, delivery and commands, and what it does not.

## Events

1. **Ordered and duplicate-free.** Within a room, a client app sees each player's events in
   order, never twice, with public and private events ordered together.
2. **Eventual state convergence.** Every attached client converges to the room's current state
   within a bounded time: by default about the sync interval (15 s) plus one round trip, even if
   the last event was lost and the room has gone quiet.
3. **Not guaranteed: delivery of every individual event.** If events are lost, the client
   recovers by snapshot, which reflects their *effects* but not each event. Apps that need every
   message (chat messages, for example) keep it: `Broadcast("message", message, keep: true)`.
4. **Kept events are caught up.** An event that a room keeps reaches every member it was sent to
   who is attached, or who comes back while it is still kept: in order, once, and before any
   newer event. If more was missed than is kept, or than one catch-up carries (100 events or
   32 KiB), the client is told (`historyGap` with the snapshot) and can page back.

In practice, events are lost only around failures: a connection that drops, a gateway or silo
that stops. The point of guarantee 3 is that your app must treat `onSnapshot` as "this is the
state now", and not assume it has seen every event that led there. Guarantee 4 is for the events
a handler marks: those the app does see, each one, for as long as the room keeps them.

### How

- Every event carries a per-player sequence number. The client holds back anything that arrives
  early, drops anything it already has, and asks for a snapshot if a gap does not close within
  a quarter of a second.
- A room that has been silent for 15 seconds is checked against the server. This catches a lost
  *last* event, which no gap would ever reveal.
- A snapshot says which sequence number it corresponds to, so events that arrive around it are
  neither repeated nor skipped.
- A kept event has a history position that is saved with the room. A client says how far it got
  when it joins again or syncs, and the snapshot it gets carries the kept events after that
  position. They reach the app through its ordinary event handlers, before the snapshot.
- How much is kept is bounded per room type: 1,000 events and 1 MiB by default, and by age if
  you set one. In a room without a storage provider the history lives in memory and ends with
  the room.
- When a room restarts on the server, its stream starts a new epoch. Clients notice and wait
  for a snapshot.

## Commands

- **Commit, then publish.** Nothing a command sends leaves the room before the command has
  committed. If the handler rejects, throws, or the save fails, the state is restored and
  nothing is sent. A client never sees a change that the room later forgets.
- **Every request has an outcome.** `ok`, `rejected` or `error`, including for handlers that
  return nothing.
- **`ok` means committed** under the room's persistence mode: saved, for a persistent room.
- **A retry never runs twice.** The client re-sends a request that has no reply with the same
  command id. The room remembers every command id from the last 10 minutes, up to the newest
  16,384 in a room, and the results its handlers returned, up to 2 MiB in a room. A retry of a
  command it remembers gets the first outcome instead of running again. If that result is no
  longer kept, or the room cannot read back what it remembers, the retry gets `unavailable` and is
  not run. The clients stop retrying when the request times out, 15 s by default, well inside 10
  minutes. A room that runs more than 16,384 commands while a request is still being retried (more
  than about 1,000 a second, for the default timeout) forgets the oldest of them, and a retry of
  one of those runs again. In a persistent room this memory is saved with the room.
- **A timeout means "unknown", not "rejected".** If no reply arrives in time, the client
  reports `OutcomeUnknownError`. The command may have been applied; sync to find out.
- **A refusal means that nothing changed.** A client that sent a command more than once can be told
  that one copy was refused while another has run, or is still running. It then waits for the other
  replies: a success counts, and the app gets the refusal only once every copy was refused. When it
  cannot know, it reports `OutcomeUnknownError`, with the refusal as its cause.
- **Commands name the room they are meant for.** A command queued for a room that was since
  closed and re-created under the same id is refused (`stale-room`). That ends only the room it was
  meant for: a client that has joined the new one by then stays in it. This also holds before the
  first snapshot of the new room has come. Until then the app still sees the old room, so a command
  it sends is meant for that one, and is refused in the same way. When that snapshot is lost, the
  client asks for it about a quarter of a second later, and again every 2 seconds until it is there.
- **A limit fails only what certainly did not happen.** `rate-limited` and `too-many-requests` say that the
  gateway did nothing with one request. A command or a first join that the client sent once fails with
  them at once: nothing changed, and the app can try again a little later. When the client had sent it
  before, an earlier copy may have arrived, so the client keeps trying by itself with the same command
  id, until there is an outcome or the time is up (`OutcomeUnknownError`). The app need not send it again
  meanwhile. The exception is a command of which the room has refused another copy: the rule for refusals
  above holds for it.
- **A limit ends no room.** When a client with many rooms reconnects and the gateway refuses some of its
  joins for their rate, the client joins those rooms again a little later.

## Events for server code

What a room sends to server code with `SendToServer` ([Rooms](rooms.md#events-for-server-code)) is a **hint** that something
has changed. None of the promises to members above holds for it. These do:

- **Only what was committed.** An event leaves the room after its operation has committed. A command that is rejected, throws
  or cannot be saved sends nothing, and neither does a retry that is answered from the record.
- **Ready means ready.** Once `SubscribeAsync` has returned, every operation that the room begins sends to the subscription.
- **In order within one operation.** Events of two operations can change places.
- **No gap that is known.** When events are known to be missing, the subscription ends and says so. It never goes on as if
  nothing had happened.

Not promised:

- **That each event arrives.** One can be lost without a sign, the last one too, for example when a silo stops between the save
  and the call. A process that is only an Orleans client can lose all of them for up to 10 seconds, when the silo it was
  connected to stops ([Hosting](hosting.md#what-happens-when-a-process-stops)).
- **That it arrives once.** An event can come twice.
- **That a loss is known at once.** When the room starts again on another silo, a listening process may find out only when it
  renews its subscriptions: every 10 seconds, or after two fifths of the room's `LeaseTimeout` when that is sooner. When the
  room cannot be reached at all, the subscription ends once a whole `LeaseTimeout` (25 s by default) has passed.

So the app subscribes, then reads the room, then follows the events; it begins again when the subscription ends as `Overflow`
or `Interrupted`, and reads again after a quiet time. Subscribing or reading can fail while a silo stops, and is then tried
again: [Rooms](rooms.md#events-for-server-code) has the whole loop. These promises need every silo to be on a version that has
these events ([Upgrading](hosting.md#events-for-server-code-from-010-preview1)). An app that needs every event keeps them in the room's state.

## What can still be lost

| Situation | What happens |
|---|---|
| The server crashes after saving a command but before sending its events | Clients catch up by snapshot; the events the command kept arrive with it. A retried request gets `ok` from the recorded outcome. |
| An in-memory room's server fails | The room is lost. Clients are told (`onClosed`, reason `lost`). Another server that stops can take it along: see [Hosting](hosting.md#what-happens-when-a-process-stops). |
| A persistent room's server fails | The room carries on elsewhere from its last save. Clients get a snapshot without reconnecting. Nobody is removed. |
| A gateway fails | Its clients reconnect to another gateway and get a snapshot. Until they do, others see them as "reconnecting". |
| A client is too slow to keep up | It is disconnected once too many messages or bytes are waiting for it, or when a write to it has not completed after 15 seconds. It reconnects and gets a snapshot. The other members of its rooms are not delayed. |
| A client was away for longer than the room keeps events, or missed more than one catch-up carries | It gets the newest kept events and the snapshot, and is told there is a gap. It can page back to what is still kept. |
| A room without storage loses its last member | The room ends, and its kept events with it. Give the room type a storage provider when history must outlive the people in the room. |

## Presence

Presence is accurate when connections close normally. When a gateway dies without notice, the
room notices within its lease timeout (25 s by default) and then shows that gateway's players as
"reconnecting". The grace period starts from that moment.

## What GrainWire is not for

- **Fast action games** that need many state updates per second with client-side prediction.
- **An unbounded message log.** A room keeps a bounded history of the events its handlers mark.
  For everything ever sent, for search, or for history that outlives the room, use your own
  store.
- **Rooms much larger than about 1,000 members.** See [benchmarks](benchmarks.md).
