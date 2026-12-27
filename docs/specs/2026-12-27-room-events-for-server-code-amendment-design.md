# A room's events for server code: amendment to the GrainWire design

Date: 2026-12-27
Status: the contract is defined in the pull request for issue [#101](https://github.com/WireFoundry/grainwire/issues/101).
Rooms do not send these events yet, and nobody can subscribe yet: section 9 has the order of the work.
Amends: sections 7.6 (delivery guarantees), 7.8 (command pipeline), 7.9 (fan-out and leases), 7.11 (concurrency
rules), 7.12 (server API) and 7.15 (security and limits) of [the GrainWire design](2026-11-15-grainwire-design.md).

## 1. What changes

Server code can send a room a command (`IRoomCommands`), and gets the outcome of that command. It cannot hear what
the room does later. Now it can: a room sends an event to a **topic** with `SendToServer`, and server code that has
subscribed to that topic of that room with `IRoomEvents` gets it. The first use is an HTTP endpoint that streams the
progress of a task from the task's room.

The wire format, the gateway, the clients and what members get do not change. `IRoomCommands.SendAsync` still
returns the outcome of its command and nothing more.

## 2. The API

In a room, beside `Broadcast` and `SendTo`:

```csharp
protected void SendToServer(string topic, string name, object? data = null);
```

In any host that is a silo or an Orleans client, from dependency injection:

```csharp
public interface IRoomEvents
{
    Task<RoomEventSubscription> SubscribeAsync(
        RoomAddress room, string incarnation, string topic, CancellationToken cancellationToken = default);
}
```

| Type | What it is |
|---|---|
| `RoomEventSubscription` | `ReadAllAsync` gives the events, one reader at a time. `End` says why the subscription ended, `DisposeAsync` ends it. |
| `RoomServerEvent` | `Room`, `Incarnation`, `Topic`, `Name`, and `Data`, the serialized payload as a `RoomPayload`. A revision, if the app needs one, is in the payload. |
| `RoomEventsEnd` | `Disposed`, `Overflow`, `Interrupted` or `RoomClosed`. |
| `RoomEventsRefusedException` | No subscription: `Code` is `room-not-found`, `stale-room` or `too-many-subscriptions`. |

Topics and event names are 1 to 128 characters of `[A-Za-z0-9_.~-]`, like room ids and command names.

## 3. What a subscription is for

- **One incarnation of one room that exists.** A room that does not exist answers `room-not-found` and is not
  created. One that was closed and created again answers `stale-room`.
- **One exact topic.** There is no wildcard and no list of topics. A topic nobody has sent to is not an error, since
  the room does not know its topics in advance.
- **Only what the room sends with `SendToServer`.** Broadcasts, private events, presence and close notices never go
  to a subscription, and events for the server never go to a member, into the history, into a snapshot or into the live
  room view. They take no place in a player's sequence.
- **No membership and no history.** A subscriber is not in `Members`, runs none of the room's hooks and does not keep an
  in-memory room alive once its last member has gone. It gets nothing from before it subscribed.

**Server code is trusted.** The room does not ask who listens. The host has to check, before it subscribes and again
whenever that may have changed, what it may show to its own caller.

## 4. What is promised

An event is a **hint** that something changed. This stays separate from the promises to members in 7.6, which do not
change.

| | |
|---|---|
| Only what was committed | An event leaves the room after its operation has committed, never before. A rejection, an exception, a payload that cannot be written or a failed save sends nothing, and neither does a retry that is answered from the record. |
| Loss | Possible. The call to a listening process is one-way, as it is to a gateway, and a silo can stop between the save and the call. |
| Duplicates | Possible. |
| Order | Events of one operation stay in the order in which the room sent them. Events of two operations can change places. |
| A known loss | Ends the subscription (section 6). It never goes on with a gap. |
| An unknown loss | Gives no sign. The last event can be lost and nothing comes after it. |

So the app keeps the truth in the room's state, puts a revision into the payload, and does this:

1. Subscribe, and wait until `SubscribeAsync` returns.
2. Read the room, and show that.
3. Follow the events, and skip those with a revision that is not higher.
4. After `Overflow` or `Interrupted`, begin again at 1. After a quiet time of its own choice, read again.

Reading before subscribing would lose what happens in between.

**Ready.** `SubscribeAsync` returns when the room itself has confirmed this subscription. Every operation that the room
begins after that sends to it. The process never answers for the room, also when it already listens to the same topic:
the room may have started again in the meantime. An event can reach the process before the confirmation does. It waits
in the subscription then.

## 5. Between a room and a process

The contract is internal (`Internal/RoomEventContracts.cs`), as nobody but GrainWire calls it.

- **`IRoomEventGrain`**, a grain interface of its own that every room will implement: `SubscribeEvents`, `RenewEvents`
  and the one-way `UnsubscribeEvents`. They run in the room's turn like everything else, and never interleave.
- **`IRoomEventObserver`**, one for each listening process, with one one-way method, `Deliver`. It is not
  `IGatewayObserver`: a gateway never gets such an event by mistake, and a listening process never gets what is
  meant for members.

**A number for each subscription.** A process has an id, new at each start, and counts its subscriptions. The room keeps
(process, number, topic). It sends a process one batch for each operation, however many subscriptions it has, and the
process gives each event to all its subscriptions to that topic. Because no number is used twice, a late request to
remove one subscription cannot remove a later one to the same topic. A request to subscribe that arrives after the
request to remove it leaves a registration nobody wants. The next renewal removes it.

**Leases.** The registrations are in the memory of the activation, never in storage.

- The room keeps them for its `LeaseTimeout` (default 25 s) after it last heard from the process, and looks every
  `LeaseCheckInterval` (default 5 s), as for gateways. So it has forgotten a process that died after at most 30 s.
- The room tells the process how long the lease is. The process renews every 10 s, or after two fifths of the lease when
  that is sooner.
- **A renewal registers nothing.** It lists the numbers the process has, and the room answers with those it does not
  know. They have missed events, so they end as `Interrupted`. Taking them back without a word would hide the loss.
- A renewal also lists the highest number given out so far. The room removes registrations that are not in the list only
  up to that number, since a later one was made while the renewal was on its way.
- When the room has not answered for a whole lease, counted from the start of the last request it did answer, the
  process ends its subscriptions to it as `Interrupted`.

## 6. How a subscription ends

A subscription ends once, and the first reason stays. `ReadAllAsync` then completes without an exception, and `End` is
set.

| `End` | When | Events that still wait |
|---|---|---|
| `Disposed` | The app disposed it, or its host stops. | Dropped |
| `Overflow` | An event did not fit any more, because the reader is too slow. | Dropped: they are older than what the app reads next, and holding them would keep the memory |
| `Interrupted` | The room was deactivated or started again, the lease ran out, or the room could not be reached for a whole lease. | Read first |
| `RoomClosed` | The room closed, or an in-memory room was lost with its silo. Subscribing to that incarnation again is refused. | Read first |

- **An event that arrives for a subscription that has ended is dropped.** Nobody gets an error for it: the room has
  long committed, and does not wait.
- **Why the end and not a mark for a gap.** With a mark there would be two ways to recover, one of them easy to
  overlook. A subscription that ended cannot be overlooked, and starting again is the path every app needs anyway.
- **Disposing does not wait for the room.** The request to remove the registration is one-way. When it is lost, the next
  renewal or the end of the lease does the same.
- **Canceling `SubscribeAsync`** leaves no subscription behind. A registration the room has made by then is removed in
  the same way.
- **Canceling a read** ends only the read. The events stay.
- **A room that closes** tells each process so. Events sent in the operation that closes the room are dropped, and not
  refused: refusing would make the closing fail, and what they point to can no longer be read. A process that misses the
  notice learns it with its next renewal.
- **A room that is deactivated** tells its processes, if it still can. Otherwise they learn it with the next renewal.

## 7. Limits

| Limit | Value | What happens at the limit |
|---|---|---|
| Events for the server in one operation, hooks and nested operations included | 64 | `SendToServer` throws `InvalidOperationException`. If the handler lets it through, the operation fails and sends nothing |
| Their payloads together | 256 KiB | The same |
| Processes that listen to one room | 64 | `too-many-subscriptions` |
| Subscriptions to one room | 4,096 | `too-many-subscriptions` |
| Subscriptions in one process | 10,000 | `too-many-subscriptions`, without asking the room |
| Events that wait in one subscription | 256 | `Overflow` |
| Their payloads together | 256 KiB | `Overflow` |
| Payloads that wait in all subscriptions of a process | 64 MiB | `Overflow` of the subscription the event was for |

One operation always fits into a subscription that has nothing waiting. The limits are constants. They become options
when an app needs others.

**A slow reader never holds up a room.** The room makes a one-way call. The process puts the event into the
subscriptions' queues and returns, and never waits for a reader.

**What can be measured** in the third part, with the instruments' names in `docs/metrics.md`: the subscriptions and
listening processes a silo's rooms have, the subscriptions a process has, how they ended, by reason, and the events that were
dropped.

A room that does not use this pays for a few references that stay null. A room that sends to the server while nobody
listens writes the payload all the same, so that a payload that cannot be written fails the first time and not only once
somebody listens.

## 8. Compatibility

- **`IRoomGrain` and `IGatewayObserver` do not change.** Gateways and command senders of an older version work with new
  silos, and the other way round. More methods on `IRoomGrain` would have worked too, but it is public, and every
  implementation outside the repository would stop compiling.
- **The public types are only added.** `SendToServer` is a new protected method of `RoomGrain<TState>`: a room that has a
  method of that name with the same parameters gets the compiler warning CS0108.
- **During an upgrade**, a room can still be active on a silo that does not know these events. Such a silo cannot
  confirm a subscription, so `SubscribeAsync` fails with an exception from Orleans, at the latest its timeout.
  Upgrade the silos before the first host that subscribes.
- **Nothing is stored**, so the saved record of a room is the same.

## 9. The order of the work

1. **The contract** (issue #101): this design, the public types with the reader's side of a subscription, and the
   internal contract. `SendToServer` checks its arguments and then throws `NotSupportedException`, and no host registers
   `IRoomEvents`, so nothing is lost without a word.
2. **Sending.** The outbox takes these events with the limits of section 7, and they leave after the commit.
3. **Subscribing.** The room's registrations, the process's observer, its renewals, and `IRoomEvents` in `AddGrainWire`
   and `AddGrainWireClient`.
4. **The proof.** Tests on a cluster of several silos, one with a silo of 0.1.0-preview.1 among them, `rooms.md`, `guarantees.md`, `hosting.md` and `security.md`.

The packages should not be released between the first part and the third.

## 10. What it is not

- **Not a queue or a stream with a memory.** An app that needs every event keeps them in the room's state. For members,
  there are kept events.
- **Not a way to watch a room.** Server code that needs what the members see gets it only if the room sends it.
- **Not Orleans streams.** They would need a provider and storage in every app, and they deliver what was published, while
  here the room decides when an event counts, with its commit.
