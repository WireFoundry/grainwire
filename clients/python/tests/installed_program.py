"""A program of a user, which package_wheel.py runs outside the repository with nothing but the wheel installed: it
joins a room of the test server, sends a command and gets the event."""

import asyncio
import sys
from typing import Any

from grainwire import EventMeta, GrainWireClient


async def main(url: str) -> None:
    changed: asyncio.Queue[int] = asyncio.Queue()

    def on_changed(data: Any, _: EventMeta) -> None:
        changed.put_nowait(data["value"])

    async with asyncio.timeout(30), await GrainWireClient.connect(url, token=lambda: "installed") as client:
        room = await client.join("counter", "installed-program", create=True)
        room.on("changed", on_changed)
        await room.request("add", {"amount": 2})
        value = await changed.get()
    if value != 2:
        raise SystemExit(f"The room's value is {value}, not 2.")


asyncio.run(main(sys.argv[1]))
