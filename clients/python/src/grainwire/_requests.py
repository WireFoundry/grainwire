"""What waits for an answer: the requests to the server, and the app's calls."""

import asyncio
import enum
from collections.abc import Callable
from dataclasses import dataclass
from typing import TypeVar

from ._errors import GrainWireError, OutcomeUnknownError
from ._protocol import ReplyMessage

T = TypeVar("T")

MAX_PENDING = 1000
"""How many commands may wait for a reply at the same time, and how many pages of a room's history."""

LEAVE_TIMEOUT = 5_000
"""How long a leave waits for its reply, in milliseconds."""

LATE_REPLY_WAIT = 3_000
"""How long a command of which one copy was refused waits for the reply to a copy that was sent on an earlier
connection, in milliseconds. A gateway passes such a reply on to the connection after it, but only when it still can."""

NOT_JOINED = "not-joined"
"""The gateway does not know that the connection is in the room."""

LIMITS = frozenset({"rate-limited", "too-many-requests"})
"""The gateway did nothing with the request, because of a limit that passes."""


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

    refused: Callable[[ReplyMessage], None] | None = None
    """For a command, which can change the room: called with every refusal, at once, also while another copy may still
    run. None for a request whose first refusal is its answer."""

    copies: int = 0
    """How many copies were handed to a connection and may have run, or may run yet: all but those the server said it
    changed nothing with."""

    awaited: int = 0
    """How many copies may still be answered: those sent on the current connection that have no reply yet."""

    refusal: ReplyMessage | None = None
    """The last refusal of a copy of a command, while another copy may have run."""

    give_up_at: int | None = None
    """When a command is given up before its time is up, because only copies of earlier connections have no
    reply yet."""

    may_have_arrived: bool = False
    """True once the request was handed to a connection: the server may have it, whatever happened to that
    connection."""

    sent_on: int | None = None
    """The number of the connection the request was last sent on. None when it was not sent, or when the gateway said
    that it did nothing with it: it is then to be sent as soon as its room is joined."""

    @property
    def is_held(self) -> bool:
        """True for a command that is not sent again for now: one copy was refused, and the reply to another, which may
        still run, is on its way. One more copy would only put off the moment at which all of them are answered."""
        return self.refusal is not None and (self.awaited > 0 or self.give_up_at is not None)

    @property
    def ends_at(self) -> int:
        """When the request is given up if no reply comes before."""
        return self.deadline if self.give_up_at is None else min(self.give_up_at, self.deadline)

    @property
    def unknown(self) -> OutcomeUnknownError:
        """The error for a request that may have been applied."""
        error = OutcomeUnknownError(self.cmd)
        error.__cause__ = self.refusal.error if self.refusal is not None else None
        return error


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
