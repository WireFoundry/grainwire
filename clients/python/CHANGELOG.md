# Changelog

## 0.1.0a1 (not yet published)

First version, for version 1 of the wire protocol: rooms with ordered events, catch-up by snapshot, presence, kept
events and their history, the user channel, safe retries, reconnecting with back-off, limits on the size of a message, on
what a server can make the client keep and on what waits for a slow network or a slow handler, and `pause()` and
`resume()`.

Changed against earlier commits of the repository:

- Fixed: a command that had run, or was still running, could be reported as one that changed nothing. When it was sent
  more than once and one copy was refused, because the player had been put out of the room meanwhile, say, or because its
  save failed, that said nothing of the other copies. The client now waits for their replies: a success counts, the
  refusal is reported once every copy was refused, and everything else is an `OutcomeUnknownError` with the refusal as its
  `__cause__`.
- Fixed: a room that was closed and created again while the client was away ended as `lost` right after the client had
  joined the new one, when a command for the old one still waited for its reply. When the first snapshot of the new room is
  lost, the client asks for it within a second instead of at the next check, up to 15 seconds later.
- Fixed: `rate-limited` and `too-many-requests`, limits that pass, ended a room that was being joined again, and failed a
  command that may have run. The room is joined a little later now, and the command is sent again until its time is up.
- `websockets` has an upper bound: versions 15 to 17.
- The package names the versions of Python it supports, 3.11 to 3.15, and all tests pass on each with the package
  installed from its wheel. CI keeps that wheel with a record of what it was tested with: see
  [Install](README.md#install).
