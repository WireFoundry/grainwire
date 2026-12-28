"""Builds the wheel of this package, tests it as a user gets it, and records what it was tested with.

    python package_wheel.py build
    python package_wheel.py test --python 3.11 --resolution lowest-direct
    python package_wheel.py record

``build`` writes the wheel to ``dist/``. ``test`` installs it in a new environment outside the repository and runs every
test with it, the live ones against the gateway built from the same commit; run it for each supported Python.
``record`` then writes ``dist/grainwire-<version>.build.json``. It needs uv, the .NET SDK and Node, and a repository
without uncommitted changes, since the record names the commit. Nothing is published.
"""

import argparse
import hashlib
import json
import os
import platform
import re
import shutil
import subprocess
import sys
import tempfile
import zipfile
from dataclasses import asdict, dataclass
from email.message import Message
from email.parser import Parser
from pathlib import Path
from xml.etree import ElementTree

CLIENT = Path(__file__).resolve().parent
REPOSITORY = CLIENT.parents[1]
DIST = CLIENT / "dist"
TEST_HOST = REPOSITORY / "tests" / "GrainWire.TestHost"

# What the environment under test says of itself.
ENVIRONMENT = """
import json, platform
from importlib.metadata import version
from grainwire._protocol import PROTOCOL_VERSION
print(json.dumps({"python": platform.python_version(), "websockets": version("websockets"),
                  "system": platform.system(), "wireVersion": PROTOCOL_VERSION}))
"""


class PackagingError(Exception):
    """Why there is no wheel, no test result or no record."""


@dataclass(frozen=True, slots=True)
class Build:
    """What ``build`` made, and from which commit."""

    file: str
    sha256: str
    commit: str
    gateway_version: str


@dataclass(frozen=True, slots=True)
class TestRun:
    """A run of all tests, with the wheel installed, in which none failed."""

    __test__ = False  # not a class of tests

    sha256: str
    commit: str
    wire_version: str
    python: str
    websockets: str
    system: str
    gateway_framework: str
    passed: int
    skipped: int


def build_wheel(dist: Path = DIST) -> Path:
    """Builds the wheel from the source distribution, and checks what is in it."""
    commit = clean_commit()
    dist.mkdir(exist_ok=True)
    for pattern in ("grainwire-*", "wheel.json", "tested-*.json", "failed-*.json"):
        for earlier in dist.glob(pattern):
            earlier.unlink()

    wheel = build_into(dist)
    check_contents(wheel, CLIENT)
    check_rebuild(wheel)
    write_json(dist / "wheel.json", asdict(Build(wheel.name, sha256(wheel), commit, gateway_version())))
    return wheel


def build_into(directory: Path) -> Path:
    """Builds the wheel in the directory. The same commit gives the same bytes, on every machine and at any time."""
    run(
        *("uv", "build", "--quiet", "--build-constraints", CLIENT / "build-constraints.txt"),
        *("--out-dir", directory, CLIENT),
    )
    wheel = only_wheel(directory)
    pack_again(wheel)
    return wheel


def pack_again(wheel: Path) -> None:
    """Writes the wheel's archive anew, with nothing in it but the files. The build backend's also has the system it ran
    on, a time and what its zlib makes of the files, so it differs between Windows and Linux."""
    with zipfile.ZipFile(wheel) as archive:
        files = sorted((entry.filename, archive.read(entry)) for entry in archive.infolist())
    with zipfile.ZipFile(wheel, "w", zipfile.ZIP_STORED) as archive:
        for name, content in files:
            entry = zipfile.ZipInfo(name, date_time=(1980, 1, 1, 0, 0, 0))
            entry.create_system = 3  # Unix, whose permissions come next
            entry.external_attr = 0o100644 << 16
            archive.writestr(entry, content)


def check_rebuild(wheel: Path) -> None:
    """Checks that a build here gives the same file."""
    with tempfile.TemporaryDirectory() as directory:
        rebuilt = build_into(Path(directory))
        if rebuilt.read_bytes() == wheel.read_bytes():
            return
        with zipfile.ZipFile(wheel) as first, zipfile.ZipFile(rebuilt) as second:
            names = sorted({*first.namelist(), *second.namelist()})
            here, there = ({name: archive.read(name) for name in archive.namelist()} for archive in (second, first))
    different = [name for name in names if here.get(name) != there.get(name)]
    raise PackagingError(f"Two builds of the same commit differ, in {', '.join(different) or 'the archive itself'}.")


def run_tests(python: str, resolution: str, dist: Path = DIST) -> Path:
    """Runs a program and then all tests with the installed wheel, and writes the result when they pass."""
    # First of all, so that no refusal below leaves a record that is of another wheel or was true before.
    discard_record(dist)
    commit = clean_commit()
    wheel, built = read_build(dist)
    if built.commit != commit:
        raise PackagingError(
            f"The wheel is of commit {built.commit}, and the repository is at {commit}. Build it again."
        )

    # From here on there is no earlier result of the same run, and there is a note that it failed, until it has passed.
    # A run that is interrupted leaves the note too.
    name = f"{platform.system()}-{python}-{resolution}.json".lower()
    result, failed = dist / f"tested-{name}", dist / f"failed-{name}"
    result.unlink(missing_ok=True)
    write_json(failed, {"sha256": built.sha256, "commit": commit})

    # The wheel may come from another machine.
    check_rebuild(wheel)

    # Always built, since the tests take a test host that is there, of whatever commit.
    framework = os.environ.get("GRAINWIRE_TEST_FRAMEWORK", "net11.0")
    run("dotnet", "build", TEST_HOST, "-f", framework, "-v", "quiet")

    with tempfile.TemporaryDirectory(prefix="grainwire-wheel-") as temporary:
        directory = Path(temporary).resolve()
        environment = directory / "environment"
        run("uv", "venv", "--quiet", "--python", python, environment)
        interpreter = environment / ("Scripts/python.exe" if os.name == "nt" else "bin/python")
        # Every build has the same version, so uv must not take an earlier one from its cache.
        install: list[str | Path] = [
            *("uv", "pip", "install", "--quiet", "--refresh-package", "grainwire"),
            *("--python", interpreter, "--resolution", resolution),
        ]
        # Named here, the dependencies are direct ones, which lowest-direct is about.
        requirements: list[str | Path] = [wheel, *(metadata(wheel).get_all("Requires-Dist") or [])]

        # First with nothing else installed, so that a dependency the package does not name shows.
        run(*install, *requirements)
        run_program(interpreter, directory)

        run(*install, "--group", f"{CLIENT / 'pyproject.toml'}:dev", *requirements)
        facts = json.loads(run(interpreter, "-I", "-c", ENVIRONMENT, cwd=directory, capture=True))

        # The tests check that the package they import is in the environment.
        report = run_pytest(interpreter, CLIENT / "tests", directory, {"GRAINWIRE_INSTALLED_IN": str(environment)})
        run("node", CLIENT.parent / "check-conformance.mjs", report)
        passed, skipped = count_tests(report)

    if clean_commit() != commit:
        raise PackagingError("The repository changed while the tests ran.")
    tested = TestRun(
        sha256=built.sha256,
        commit=commit,
        wire_version=facts["wireVersion"],
        python=facts["python"],
        websockets=facts["websockets"],
        system=facts["system"],
        gateway_framework=framework,
        passed=passed,
        skipped=skipped,
    )
    write_json(result, asdict(tested))
    failed.unlink()
    return result


def run_pytest(interpreter: Path, tests: Path, directory: Path, environment: dict[str, str]) -> Path:
    """Runs all tests there are in ``tests`` from another directory, and returns the report."""
    report = directory / "test-results.xml"
    run(
        *(interpreter, "-m", "pytest", "--config-file", CLIENT / "pyproject.toml", "--rootdir", CLIENT),
        *("-p", "no:cacheprovider", "--junit-xml", report, tests),
        cwd=directory,
        environment=environment,
    )
    return report


def write_record(dist: Path = DIST) -> Path:
    """Writes the build record from the results of ``test``. There is none when a run failed, or when a supported Python
    was not tested."""
    discard_record(dist)
    wheel, built = read_build(dist)
    about = metadata(wheel)

    if failed := sorted(file.stem.removeprefix("failed-") for file in dist.glob("failed-*.json")):
        raise PackagingError(f"A test run did not pass: {', '.join(failed)}. Run it again, or build again.")
    runs = [TestRun(**json.loads(file.read_text("utf-8"))) for file in sorted(dist.glob("tested-*.json"))]
    for tested in runs:
        if (tested.sha256, tested.commit) != (built.sha256, built.commit):
            raise PackagingError(
                f"The run on {tested.system} with Python {tested.python} was of another wheel or commit."
            )
    supported = supported_pythons(about)
    untested = [version for version in supported if version not in {minor(tested.python) for tested in runs}]
    if untested:
        raise PackagingError(f"No test run with Python {', '.join(untested)}, which the package says it supports.")
    [wire_version] = {tested.wire_version for tested in runs}

    path = dist / f"grainwire-{about['Version']}.build.json"
    write_json(
        path,
        {
            "package": about["Name"],
            "version": about["Version"],
            "wheel": {"file": built.file, "sha256": built.sha256},
            "commit": built.commit,
            "wireVersion": int(wire_version),
            "python": {"requires": about["Requires-Python"], "supported": supported},
            "dependencies": about.get_all("Requires-Dist") or [],
            "gateway": {"commit": built.commit, "version": built.gateway_version},
            "tested": [
                {
                    "system": tested.system,
                    "python": tested.python,
                    "websockets": tested.websockets,
                    "gatewayFramework": tested.gateway_framework,
                    "passed": tested.passed,
                    "skipped": tested.skipped,
                }
                for tested in sorted(runs, key=lambda each: (each.system, numbers(each.python), each.websockets))
            ],
        },
    )
    return path


def discard_record(dist: Path) -> None:
    for earlier in dist.glob("grainwire-*.build.json"):
        earlier.unlink()


def check_contents(wheel: Path, client: Path) -> None:
    """Checks that the wheel has every file of the package and the licence as they are in the client's directory, the
    three files that every wheel has about itself, and nothing else."""
    source = client / "src"
    info = "-".join(wheel.name.split("-")[:2]) + ".dist-info"
    about = {f"{info}/{name}" for name in ("METADATA", "WHEEL", "RECORD")}
    expected = {
        file.relative_to(source).as_posix(): file.read_bytes()
        for file in source.rglob("*")
        if file.is_file() and "__pycache__" not in file.parts
    }
    expected[f"{info}/licenses/LICENSE"] = (client / "LICENSE").read_bytes()

    with zipfile.ZipFile(wheel) as archive:
        names = archive.namelist()
        packed = {name: archive.read(name) for name in names}
    wrong = {name for name in names if names.count(name) > 1} | (about - packed.keys())
    wrong |= {name for name in (expected.keys() | packed.keys()) - about if expected.get(name) != packed.get(name)}
    if wrong:
        raise PackagingError(f"Missing in the wheel, not of it, or not as in the source: {', '.join(sorted(wrong))}.")


def run_program(interpreter: Path, directory: Path) -> None:
    """Runs a program of a user, in a directory of its own, against the gateway."""
    sys.path.insert(0, str(CLIENT / "tests"))
    from live_server import LiveServer

    program = shutil.copy(CLIENT / "tests" / "installed_program.py", directory)
    with LiveServer.start() as server:
        run(interpreter, "-I", program, server.url, cwd=directory)


def read_build(dist: Path) -> tuple[Path, Build]:
    """The wheel that ``build`` made, and what it noted about it."""
    try:
        built = Build(**json.loads((dist / "wheel.json").read_text("utf-8")))
    except FileNotFoundError:
        raise PackagingError("There is no wheel. Build it first.") from None
    wheel = only_wheel(dist)
    if (wheel.name, sha256(wheel)) != (built.file, built.sha256):
        raise PackagingError(f"{wheel.name} is not the wheel that was built. Build it again.")
    return wheel, built


def only_wheel(dist: Path) -> Path:
    wheels = list(dist.glob("grainwire-*.whl"))
    if len(wheels) != 1:
        raise PackagingError(f"There is one wheel in {dist}, not {len(wheels)}.")
    return wheels[0]


def metadata(wheel: Path) -> Message:
    with zipfile.ZipFile(wheel) as archive:
        [name] = [name for name in archive.namelist() if name.endswith(".dist-info/METADATA")]
        return Parser().parsestr(archive.read(name).decode())


def supported_pythons(about: Message) -> list[str]:
    """The versions the package's classifiers name, such as 3.11."""
    found = (
        re.fullmatch(r"Programming Language :: Python :: (3\.\d+)", line) for line in about.get_all("Classifier") or []
    )
    versions = sorted((match[1] for match in found if match), key=numbers)
    if not versions:
        raise PackagingError("The package names no version of Python it supports.")
    return versions


def count_tests(report: Path) -> tuple[int, int]:
    """How many tests passed and how many were skipped, in a run without failures."""
    suites = list(ElementTree.parse(report).getroot().iter("testsuite"))
    total, failures, errors, skipped = (
        sum(int(suite.attrib[name]) for suite in suites) for name in ("tests", "failures", "errors", "skipped")
    )
    passed = total - failures - errors - skipped
    if failures or errors or passed == 0:
        raise PackagingError(f"{passed} tests passed, {failures} failed and {errors} had an error.")
    return passed, skipped


def clean_commit(repository: Path = REPOSITORY) -> str:
    """The commit of the repository, which has to be all there is in it."""
    # Not git status, which also names a file that differs in its line endings only: on Windows the build of the test
    # host writes one of the committed files with others.
    changed = run("git", "diff", "HEAD", "--name-only", cwd=repository, capture=True)
    changed += run("git", "ls-files", "--others", "--exclude-standard", cwd=repository, capture=True)
    if changed:
        raise PackagingError(f"Commit these files first, since the record names the commit:\n{changed.rstrip()}")
    return run("git", "rev-parse", "HEAD", cwd=repository, capture=True).strip()


def gateway_version() -> str:
    version = ElementTree.parse(REPOSITORY / "Directory.Build.props").getroot().findtext("PropertyGroup/Version")
    if not version:
        raise PackagingError("Directory.Build.props has no version.")
    return version


def python_version(text: str) -> str:
    if not re.fullmatch(r"3\.\d+", text):
        raise argparse.ArgumentTypeError(f"{text!r} is not a version such as 3.11")
    return text


def minor(version: str) -> str:
    return ".".join(version.split(".")[:2])


def numbers(version: str) -> list[int]:
    return [int(number) for number in re.findall(r"\d+", version)]


def sha256(file: Path) -> str:
    return hashlib.sha256(file.read_bytes()).hexdigest()


def write_json(file: Path, content: object) -> None:
    file.write_text(json.dumps(content, indent=2) + "\n", "utf-8", newline="\n")


def run(
    *command: str | Path, cwd: Path = CLIENT, environment: dict[str, str] | None = None, capture: bool = False
) -> str:
    """Runs a program to its end. What it prints is returned when captured, and shown otherwise."""
    # What the caller has set for Python, pytest or the build backend must not reach them: it could lend the environment
    # under test other packages, leave tests out or change the wheel.
    of_caller = ("PYTHON", "PYTEST_", "HATCH_", "VIRTUAL_ENV", "SOURCE_DATE_EPOCH")
    variables = {name: value for name, value in os.environ.items() if not name.startswith(of_caller)}
    try:
        done = subprocess.run(
            [str(part) for part in command],
            cwd=cwd,
            env=variables | (environment or {}),
            stdout=subprocess.PIPE if capture else None,
            encoding="utf-8",
            check=True,
        )
    except FileNotFoundError:
        raise PackagingError(f"{command[0]} is not installed.") from None
    except subprocess.CalledProcessError as error:
        raise PackagingError(f"{Path(command[0]).name} failed with exit code {error.returncode}.") from None
    return done.stdout or ""


def main() -> int:
    parser = argparse.ArgumentParser(description="Builds, tests and records the wheel of the Python client.")
    commands = parser.add_subparsers(dest="command", required=True)
    commands.add_parser("build", help="build the wheel and check what is in it")
    options = commands.add_parser("test", help="run all tests with the installed wheel")
    options.add_argument("--python", required=True, type=python_version, help="the version of Python, such as 3.11")
    options.add_argument("--resolution", choices=["highest", "lowest-direct"], default="highest")
    commands.add_parser("record", help="write the build record from the test results")
    arguments = parser.parse_args()
    try:
        match arguments.command:
            case "build":
                written = build_wheel()
            case "test":
                written = run_tests(arguments.python, arguments.resolution)
            case _:
                written = write_record()
    except PackagingError as error:
        print(error, file=sys.stderr)
        return 1
    print(written)
    return 0


if __name__ == "__main__":
    sys.exit(main())
