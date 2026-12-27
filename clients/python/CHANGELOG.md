# Changelog

## 0.1.0a1 (not yet published)

First version, for version 1 of the wire protocol: rooms with ordered events, catch-up by snapshot, presence, kept
events and their history, the user channel, safe retries, reconnecting with back-off, limits on the size of a message, on
what a server can make the client keep and on what waits for a slow network or a slow handler, and `pause()` and
`resume()`.

Changed against earlier commits of the repository:

- Fixed: a command that had run could be reported as one that changed nothing. When its reply was lost and it was sent
  again, the server could refuse the second copy without looking what became of the first, because the player had been put
  out of the room, say, or the room was closed. That is an `OutcomeUnknownError` now, with the refusal as its `__cause__`.
- Fixed: a room that was closed and created again while the client was away ended as `lost` right after the client had
  joined the new one, when a command for the old one still waited for its reply.
- Fixed: `rate-limited` and `too-many-requests`, limits that pass, ended a room that was being joined again, and failed a
  command that may have run. The room is joined a little later now, and the command is sent again until its time is up.
- `websockets` has an upper bound: versions 15 to 17.
