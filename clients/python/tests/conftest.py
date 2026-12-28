"""Runs the tests that are ``async def``: on an event loop whose time the test controls when it uses the ``gateway``."""

import asyncio
import inspect
import os
from collections.abc import Iterator
from pathlib import Path

import pytest
from live_server import LiveServer
from scripted_gateway import ScriptedGateway, VirtualLoop

import grainwire


def pytest_sessionstart() -> None:
    """Refuses to test the source when package_wheel.py wants the installed package tested."""
    installed_in = os.environ.get("GRAINWIRE_INSTALLED_IN")
    imported = Path(grainwire.__file__).resolve()
    if installed_in and not imported.is_relative_to(Path(installed_in).resolve()):
        raise pytest.UsageError(f"The tests import {imported}, which is not the package installed in {installed_in}.")


@pytest.hookimpl(tryfirst=True)
def pytest_pyfunc_call(pyfuncitem: pytest.Function) -> bool | None:
    function = pyfuncitem.obj
    if not inspect.iscoroutinefunction(function):
        return None
    arguments = {name: pyfuncitem.funcargs[name] for name in inspect.signature(function).parameters}
    gateway = arguments.get("gateway")

    async def run() -> None:
        if not isinstance(gateway, ScriptedGateway):
            async with asyncio.timeout(60):
                await function(**arguments)
        else:
            await function(**arguments)
            gateway.finish()

    with asyncio.Runner(loop_factory=None if gateway is None else VirtualLoop) as runner:
        runner.run(run())
    return True


@pytest.fixture
def gateway() -> ScriptedGateway:
    return ScriptedGateway()


@pytest.fixture(scope="session")
def server() -> Iterator[LiveServer]:
    with LiveServer.start() as server:
        yield server
