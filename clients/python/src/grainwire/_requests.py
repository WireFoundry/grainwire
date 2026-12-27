"""What waits for an answer: the requests to the server, and the app's calls."""

import asyncio
import enum
from collections.abc import Callable
from dataclasses import dataclass
from typing import TypeVar

from ._errors import GrainWireError
from ._protocol import ReplyMessage

T = TypeVar("T")

MAX_PENDING = 1000
"""How many commands may wait for a reply at the same time, and how many pages of a room's history."""

LEAVE_TIMEOUT = 5_000
"""How long a leave waits for its reply, in milliseconds."""


NOT_JOINED = "not-joined"
"""The gateway does not know that the connection is in the room."""

LIMITS = frozenset({"rate-limited", "too-many-requests"})
"""The gateway did nothing with the request, because of a limit that passes."""

_REFUSED_UNSEEN = LIMITS | {
    NOT_JOINED,
    "room-not-found",
    "stale-room",
    "not-member",
    "forbidden",
    "unknown-command",
    "unknown-room-type",
}
"""What the server checks before it looks whether it knows a command id."""


class Kind(enum.Enum):
    """What a request is for. A leave is over once the room is joined anew."""

    JOIN = enum.auto()
    SYNC = enum.auto()
    LEAVE = enum.auto()
    COMMAND = enum.auto()


@dataclass(eq=False, slots=True)
class PendingRequest:
    """A request that waits for its reply."""

    cmd: str
    kind: Kind
    room: str
    """The key of the room it is for."""
    topic: str
    payload: bytes
    deadline: int
    last_sent_at: int
    done: Callable[[ReplyMessage | GrainWireError], None]
    """Called once: with the reply, whatever its status, or with why there is none."""

    copies: int = 0
    """How many copies were handed to a connection, without those the gateway said it did nothing with."""

    may_have_arrived: bool = False
    """True once the request was handed to a connection: the server may have it, whatever happened to that
    connection."""

    sent_on: int | None = None
    """The number of the connection the request was last sent on. None when it was not sent, or when the gateway said
    that it did nothing with it: it is then to be sent as soon as its room is joined."""

    def is_in_doubt_after(self, reply: ReplyMessage) -> bool:
        """True when an earlier copy may have run although this reply says that nothing changed: it refuses a later copy
        before the room looked whether it knows the command id, so it speaks of that copy alone."""
        return self.copies > 1 and reply.status != "ok" and reply.code in _REFUSED_UNSEEN


async def outcome(future: asyncio.Future[T], cancelled: Callable[[], None]) -> T:
    """Waits for a future that only this call waits for, and tells when the caller is cancelled first."""
    try:
        return await future
    except asyncio.CancelledError:
        if future.done() and not future.cancelled():
            future.exception()  # looked at, so that asyncio does not report it as forgotten
        cancelled()
        raise


def settle(future: asyncio.Future[T], result: T | Exception) -> None:
    """Completes a future, unless it is over already."""
    if future.done():
        return
    if isinstance(result, Exception):
        future.set_exception(result)
    else:
        future.set_result(result)
