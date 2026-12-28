# A room's events for server code: amendment to the GrainWire design

Date: 2026-12-27
Status: done. Section 9 has the four parts and their issues.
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
| Only what was committed | An event leaves the room after its operation has committed, never before. A rejection, an exception, a payload that cannot be written or a failed save sends nothing, and neither does a retry that is answered from the record. Work that a handler or hook left running cannot send any more once that handler or hook has ended, also not with a later operation: `SendToServer` throws `InvalidOperationException`, since the event would go out with a commit that is not its own. |
| Nothing from a command that failed | Neither from its handler nor from `OnPresenceChanged`, when that ran because the command attached its sender. The presence change itself is committed and members get it, and so is what the hook changed in the state. An app that sends its server code presence has to read the room now and then, as after any loss without a sign. |
| Loss | Possible. The call to a listening process is one-way, as it is to a gateway, and a silo can stop between the save and the call. A storage provider can also save the record and then report a failure: the room sends nothing then, and a retry of the command is answered from the record. |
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
in the subscription then. A confirmation that is out of date does not count (section 5). A room can still stop right
after it has confirmed. That is a loss like any other, and ends the subscription.

## 5. Between a room and a process

The contract is internal (`Internal/RoomEventContracts.cs`), as nobody but GrainWire calls it.

- **`IRoomEventGrain`**, a grain interface of its own that every room implements: `SubscribeEvents`, `RenewEvents`
  and the one-way `UnsubscribeEvents`. They run in the room's turn like everything else, and never interleave.
- **`IRoomEventObserver`**, one for each listening process, with one one-way method, `Deliver`. It is not
  `IGatewayObserver`: a gateway never gets such an event by mistake, and a listening process never gets what is
  meant for members.

The bookkeeping of both sides is apart from the calls: `RoomEventRegistrations` for the room and `RoomEventReaders` for the
process. `RoomEventDeliveryTests` runs one against the other and lets requests, answers and batches arrive in every order
this section names. `RoomEvents` is the service: it makes the process's calls and has its clock. Each incarnation of a room it
listens to has a timer of its own, so a room that does not answer holds up no other.

**A number for each subscription.** A process has an id, new at each start, and counts its subscriptions. The room keeps
(process, number, topic). No number is used twice, and a process asks for each only once.

- **A batch names the numbers it is for.** The room sends a process one batch for each operation. Each event in it lists the
  subscriptions the room had for its topic at that moment, and the process gives it to those only. So an event that is
  late never reaches a subscription to the same topic that was made after it.
- **An end names its numbers too.** A late `Interrupted` from an earlier activation ends the subscriptions that
  activation had, and none that was made since.
- **A request to subscribe names the lowest number the process still has for that room.** The room removes the process's
  registrations below it. Every request to subscribe renews the lease of the process, and an app whose subscriptions are all
  shorter than 10 s makes no renewal: a registration whose removal was lost would stay for as long as the app goes on.
  Numbers below the lowest never come back, so such a request can arrive however late.
- **A late request to remove a subscription** cannot remove a later one to the same topic. A request to subscribe that
  arrives after the request to remove it leaves a registration nobody wants. The process passes over what comes for it, and
  the next renewal removes it.

**Leases.** The registrations are in the memory of the activation, never in storage.

- The room keeps them for its `LeaseTimeout` (default 25 s) after it last heard from the process, and looks every
  `LeaseCheckInterval` (default 5 s), as for gateways. So it has forgotten a process that died after at most 30 s.
- The room tells the process how long the lease is. The process renews every 10 s, or after two fifths of the lease when
  that is sooner. It also renews while it only waits for a confirmation.
- When the room has not answered for a subscription for a whole lease, the process ends it as `Interrupted`. This counts for
  each one from the start of the last request whose answer said that the room has it: its own, or a renewal that listed it.
  A confirmation of another subscription does not count: the room can have started again before, and lost this one.
- A confirmation that was under way for a whole lease itself is not trusted either: the room may have forgotten the
  subscription again. The process subscribes with another number.
- A new subscription does not put off the renewal. Its answer says nothing about those made before, and an app that keeps
  subscribing would never find out that the room had lost them.
- `LeaseTimeout` comes from the app. For listening processes the room takes one under 250 ms as 250 ms and one over a day as a
  day, so that they neither renew without a pause nor set a timer to what a timer cannot have. It keeps to that lease itself
  and tells it to the process, so both count with the same one.
- A room stays active as long as somebody listens, since the renewals are calls like any other. An in-memory room still ends
  with its last member.

**A renewal** has three things, taken in one step: the numbers the room has confirmed, those that are **pending** (given
out, and neither confirmed nor given up), and the highest number given out so far.

- **It registers nothing.** The room answers with the numbers of both lists that it does not have. Taking them back
  without a word would hide that events were missed.
- **It removes what was given up:** registrations that are in neither list, up to the highest number. A pending one is in a
  list, and one that was made while the renewal was on its way is above that number. So neither is removed.
- **A confirmed number the room does not have** was lost, since it was registered before the renewal was made. The
  subscription ends as `Interrupted`.
- **A pending number the room does not have** was lost, or its request has not arrived yet. The process cannot tell which.
  If the confirmation is still to come, it is worth nothing any more: the process gives the number up and subscribes again
  with another one, inside the same call of `SubscribeAsync`. The caller's token ends that.
- If the confirmation came before this answer, the answer changes nothing for that number. The next renewal lists it as
  confirmed, and that answer counts.

An example: number 1 is confirmed, number 2 is pending, and the process sends the renewal `confirmed [1], pending [2],
up to 2`.

| What the room gets, in order | The room's answer | The process hears first | What happens |
|---|---|---|---|
| Subscribe 2, renewal | Unknown: none | Either | 2 stays registered. `SubscribeAsync` returns, and 2 gets the next event |
| Renewal, subscribe 2 | Unknown: 2 | The answer | 2 is given up when its confirmation comes, and 3 is subscribed. `SubscribeAsync` returns 3. The next renewal removes 2 from the room |
| Renewal, subscribe 2 | Unknown: 2 | The confirmation | `SubscribeAsync` returns 2, which is registered. The answer ends nothing, and the next renewal finds 2 |
| Subscribe 2, the room starts again, renewal | Unknown: 1, 2 | The answer | 1 ends as `Interrupted`. 2 is given up when its confirmation comes, and 3 is subscribed |
| Subscribe 2, the room starts again, renewal | Unknown: 1, 2 | The confirmation | 1 ends as `Interrupted`. `SubscribeAsync` returns 2, and the next renewal ends it as `Interrupted` |

**An end that overtakes the confirmation** is treated like such an answer: the confirmation is worth nothing, and the
process subscribes again. If the room has closed, that attempt is refused.

## 6. How a subscription ends

A subscription ends once, and the first reason stays. `ReadAllAsync` then completes without an exception, and `End` is
set.

| `End` | When | Events that still wait |
|---|---|---|
| `Disposed` | The app disposed it, or its host stops. | Dropped |
| `Overflow` | An event did not fit any more, into this subscription or into what all of the process may hold. | Dropped: they are older than what the app reads next, and holding them would keep the memory |
| `Interrupted` | A room with a storage provider was deactivated or started again, the lease ran out, or the room could not be reached for a whole lease. | Read first |
| `RoomClosed` | The room closed, or an in-memory room was deactivated or lost with its silo. Subscribing to that incarnation again is refused. | Read first |

- **An event that arrives for a subscription that has ended is dropped.** Nobody gets an error for it: the room has
  long committed, and does not wait.
- **Why the end and not a mark for a gap.** With a mark there would be two ways to recover, one of them easy to
  overlook. A subscription that ended cannot be overlooked, and starting again is the path every app needs anyway.
- **Disposing does not wait for the room.** The request to remove the registration is one-way. When it is lost, the next
  renewal, the next request to subscribe or the end of the lease does the same.
- **Canceling `SubscribeAsync`** leaves no subscription behind. A registration the room has made by then is removed in
  the same way.
- **Canceling a read** ends only the read. The events stay.
- **A room that closes** tells each process so. Events sent in the operation that closes the room are dropped, and not
  refused: refusing would make the closing fail, and what they point to can no longer be read. A process that misses the
  notice learns it with its next renewal. The same holds for the operation with which an in-memory room ends because its
  last member has gone.
- **A room that is deactivated** tells its processes, if it still can. Otherwise they learn it with the next renewal. When a
  silo stops, that is the rule for processes that are only Orleans clients: the silo sends its clients away before it
  deactivates its rooms. Processes that are silos are told.
- **A silo that stops ends rooms on other silos too.** With Orleans' default grain directory, the grains whose entry was on that
  silo are deactivated wherever they are. For an in-memory room that is its end, for its members as for its listeners.
- **A room that turns out to be gone.** A storage provider can delete the record of a closing room and then report a failure.
  The room reads its record again, finds none, and tells its processes `RoomClosed`. When the delete did fail, the room goes
  on, and so do the subscriptions.
- **A host that stops** ends its subscriptions as `Disposed` while it can still reach the rooms, in the last stage of the
  Orleans lifecycle, which is the first to stop. It asks each room once, with a renewal that lists nothing, and waits for the
  answers for at most 2 seconds. A one-way request for each subscription would be lost with the connections that close right
  after. `SubscribeAsync` throws `ObjectDisposedException` from then on.

## 7. Limits

| Limit | Value | What happens at the limit |
|---|---|---|
| Events for the server in one operation, hooks and nested operations included | 64 | `SendToServer` throws `InvalidOperationException`, and that event is not sent. If the handler lets it through, the command fails and sends nothing. A hook that lets it through fails as a hook does: what it sent is dropped, does not count any more, and the operation it ran in commits. The exception is a stored room with `RollbackMode.None`: a failed hook of any kind makes it read its record again, so the whole operation is `not-committed` and sends nothing |
| Their payloads together | 256 KiB | The same |
| Processes that listen to one room | 64 | `too-many-subscriptions` |
| Subscriptions to one room | 4,096 | `too-many-subscriptions` |
| Subscriptions in one process | 10,000 | `too-many-subscriptions`, without asking the room |
| Events that wait in one subscription | 256 | `Overflow` |
| Their payloads together | 256 KiB | `Overflow` |
| Payloads that wait in all subscriptions of a process | 64 MiB | `Overflow` of the subscription the event was for |

A subscription that ended as `Interrupted` or `RoomClosed` counts until its events are read, or dropped by disposing it. So an
app has to dispose the ones that have ended, too.

One operation always fits into a subscription that has nothing waiting. The limits are constants. They become options
when an app needs others.

**A slow reader never holds up a room.** The room makes a one-way call. The process puts the event into the
subscriptions' queues and returns, and never waits for a reader.

**What can be measured**, with the instruments in [`docs/metrics.md`](../metrics.md#events-for-server-code): the subscriptions
and listening processes a silo's rooms have, the subscriptions a process has, how they ended, by reason, and the events that
an overflow threw away.

A room that does not use this pays for a few references that stay null, and for the marker that tells a handler's or
hook's own work from work left running: about 100 bytes for each call of a handler or hook. A room that sends to the server while nobody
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
- **An older silo on the way is enough.** Orleans reads a message wherever it passes, so a client's request that goes through
  an older silo fails, also when the room is on a new one. An event that would go through an older silo to a client is lost,
  and the subscription goes on, since its renewals may take another way. Nothing in this version can prevent that: the older
  silo does not know the interfaces. So the order of the upgrade is part of the contract.
- **Nothing is stored**, so the saved record of a room is the same.

## 9. The order of the work

1. **The contract** (issue [#101](https://github.com/WireFoundry/grainwire/issues/101)): this design, the public types with the reader's side of a subscription, the
   internal contract, and the bookkeeping of both sides. `SendToServer` only checked its arguments and then threw
   `NotSupportedException`. No host registers `IRoomEvents` before the third part.
2. **Sending** (issue [#106](https://github.com/WireFoundry/grainwire/issues/106)). The outbox takes these events with the limits of section 7, and they leave after the commit.
3. **Subscribing** (issue [#111](https://github.com/WireFoundry/grainwire/issues/111)). The room's grain methods, leases and limits, its notice when it closes or is deactivated, the
   process's observer and renewals, and `IRoomEvents` in `AddGrainWire` and `AddGrainWireClient`.
4. **The proof** (issue [#114](https://github.com/WireFoundry/grainwire/issues/114)). Tests on clusters of several silos
   (`RoomEventClusterTests`), and with a silo of 0.1.0-preview.1 among them (`RoomEventUpgradeTests`), `rooms.md`,
   `guarantees.md`, `hosting.md` and `security.md`.

The packages should not be released between the first part and the third.

## 10. What it is not

- **Not a queue or a stream with a memory.** An app that needs every event keeps them in the room's state. For members,
  there are kept events.
- **Not a way to watch a room.** Server code that needs what the members see gets it only if the room sends it.
- **Not Orleans streams.** They would need a provider and storage in every app, and they deliver what was published, while
  here the room decides when an event counts, with its commit.
