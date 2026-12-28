"""package_wheel.py: what a wheel must have, and when there is no build record."""

import json
import platform
import re
import sys
import zipfile
from collections.abc import Callable
from dataclasses import asdict, replace
from pathlib import Path

import pytest

import package_wheel
from package_wheel import Build, PackagingError, TestRun

COMMIT = "c" * 40
NAME = "grainwire-1.2.3-py3-none-any.whl"
PACKAGE = {"grainwire/__init__.py": "x = 1\n", "grainwire/py.typed": ""}
INFO = {
    "grainwire-1.2.3.dist-info/METADATA": "Name: grainwire\nVersion: 1.2.3\nRequires-Python: >=3.9\n"
    "Classifier: Programming Language :: Python :: 3 :: Only\n"
    "Classifier: Programming Language :: Python :: 3.10\n"
    "Classifier: Programming Language :: Python :: 3.9\n"
    "Requires-Dist: websockets<18,>=15\n\nThe README.\n",
    "grainwire-1.2.3.dist-info/WHEEL": "Wheel-Version: 1.0\n",
    "grainwire-1.2.3.dist-info/RECORD": "",
    "grainwire-1.2.3.dist-info/licenses/LICENSE": "MIT",
}


class Dist:
    """A directory with a wheel that was built, for 3.9 and 3.10."""

    def __init__(self, path: Path) -> None:
        self.path = path
        write_wheel(path / NAME, PACKAGE | INFO)
        self.sha256 = package_wheel.sha256(path / NAME)
        self.record = path / "grainwire-1.2.3.build.json"
        self._write("wheel.json", Build(NAME, self.sha256, COMMIT, "0.1.0-preview.1"))
        self.run = TestRun(self.sha256, COMMIT, "1", "3.10.4", "17.4", "Linux", "net11.0", passed=300, skipped=1)

    def tested(self, *runs: TestRun) -> None:
        for number, run in enumerate(runs):
            self._write(f"tested-{number}.json", run)

    def _write(self, name: str, content: Build | TestRun) -> None:
        (self.path / name).write_text(json.dumps(asdict(content)), "utf-8")


@pytest.fixture
def dist(tmp_path: Path) -> Dist:
    return Dist(tmp_path)


def write_wheel(path: Path, files: dict[str, str]) -> None:
    with zipfile.ZipFile(path, "w") as archive:
        for name, content in files.items():
            archive.writestr(name, content)


def test_the_record_names_the_wheel_the_gateway_and_every_run(dist: Dist) -> None:
    dist.tested(dist.run, replace(dist.run, python="3.9.20", websockets="15.0", system="Windows", skipped=2))

    assert package_wheel.write_record(dist.path) == dist.record

    assert json.loads(dist.record.read_text("utf-8")) == {
        "package": "grainwire",
        "version": "1.2.3",
        "wheel": {"file": NAME, "sha256": dist.sha256},
        "commit": COMMIT,
        "wireVersion": 1,
        "python": {"requires": ">=3.9", "supported": ["3.9", "3.10"]},
        "dependencies": ["websockets<18,>=15"],
        "gateway": {"commit": COMMIT, "version": "0.1.0-preview.1"},
        "tested": [
            {
                "system": "Linux",
                "python": "3.10.4",
                "websockets": "17.4",
                "gatewayFramework": "net11.0",
                "passed": 300,
                "skipped": 1,
            },
            {
                "system": "Windows",
                "python": "3.9.20",
                "websockets": "15.0",
                "gatewayFramework": "net11.0",
                "passed": 300,
                "skipped": 2,
            },
        ],
    }


def test_there_is_no_record_when_a_supported_python_was_not_tested(dist: Dist) -> None:
    dist.tested(dist.run, replace(dist.run, python="3.9.20"))
    package_wheel.write_record(dist.path)
    dist.tested(dist.run, replace(dist.run, python="3.10.5"))

    with pytest.raises(PackagingError, match=r"No test run with Python 3\.9,"):
        package_wheel.write_record(dist.path)

    assert not dist.record.exists(), "the earlier record is gone"


@pytest.mark.parametrize("field", ["sha256", "commit"])
def test_there_is_no_record_when_a_run_was_of_another_wheel_or_commit(dist: Dist, field: str) -> None:
    other = replace(dist.run, python="3.9.20")
    dist.tested(dist.run, replace(other, sha256="0" * 64) if field == "sha256" else replace(other, commit="d" * 40))

    with pytest.raises(PackagingError, match=r"Python 3\.9\.20 was of another wheel or commit"):
        package_wheel.write_record(dist.path)

    assert not dist.record.exists()


def test_a_run_that_fails_takes_the_earlier_result_and_the_record_away(
    dist: Dist, monkeypatch: pytest.MonkeyPatch
) -> None:
    dist.tested(dist.run, replace(dist.run, python="3.9.20"))
    package_wheel.write_record(dist.path)
    earlier = dist.path / f"tested-{platform.system().lower()}-3.10-highest.json"
    earlier.write_text(json.dumps(asdict(dist.run)), "utf-8")

    def fail(*_: object, **__: object) -> str:
        raise PackagingError("It fails before the first test.")

    monkeypatch.setattr(package_wheel, "clean_commit", lambda: COMMIT)
    monkeypatch.setattr(package_wheel, "run", fail)
    with pytest.raises(PackagingError, match="before the first test"):
        package_wheel.run_tests("3.10", "highest", dist.path)

    assert not dist.record.exists()
    assert not earlier.exists()
    # Also when another run with the same Python passed, with the oldest dependencies, say.
    with pytest.raises(PackagingError, match=r"did not pass: \w+-3\.10-highest\."):
        package_wheel.write_record(dist.path)
    assert not dist.record.exists()


@pytest.mark.parametrize(
    "make",
    [package_wheel.write_record, lambda path: package_wheel.run_tests("3.10", "highest", path)],
    ids=["record", "test"],
)
def test_there_is_no_record_when_the_wheel_changed_after_it_was_built(
    dist: Dist, monkeypatch: pytest.MonkeyPatch, make: Callable[[Path], Path]
) -> None:
    monkeypatch.setattr(package_wheel, "clean_commit", lambda: COMMIT)
    dist.tested(dist.run, replace(dist.run, python="3.9.20"))
    package_wheel.write_record(dist.path)
    write_wheel(dist.path / NAME, PACKAGE | INFO | {"grainwire/__init__.py": "x = 2\n"})

    with pytest.raises(PackagingError, match="is not the wheel that was built"):
        make(dist.path)

    assert not dist.record.exists()


def without(name: str) -> dict[str, str]:
    return {other: content for other, content in (PACKAGE | INFO).items() if other != name}


@pytest.mark.parametrize(
    ("packed", "named"),
    [
        (without("grainwire/py.typed"), "grainwire/py.typed"),
        (PACKAGE | INFO | {"tests/conftest.py": ""}, "tests/conftest.py"),
        (PACKAGE | INFO | {"grainwire/__init__.py": "x = 2\n"}, "grainwire/__init__.py"),
        (without("grainwire-1.2.3.dist-info/RECORD"), "grainwire-1.2.3.dist-info/RECORD"),
        (without("grainwire-1.2.3.dist-info/licenses/LICENSE"), "grainwire-1.2.3.dist-info/licenses/LICENSE"),
        (
            PACKAGE | INFO | {"grainwire-1.2.3.dist-info/licenses/LICENSE": "Other"},
            "grainwire-1.2.3.dist-info/licenses/LICENSE",
        ),
        (
            PACKAGE | INFO | {"grainwire-1.2.3.dist-info/extra_metadata/debug.log": ""},
            "grainwire-1.2.3.dist-info/extra_metadata/debug.log",
        ),
        (PACKAGE | INFO | {"other-1.0.dist-info/METADATA": ""}, "other-1.0.dist-info/METADATA"),
    ],
)
def test_a_wheel_has_the_files_of_the_package_and_nothing_else(
    tmp_path: Path, packed: dict[str, str], named: str
) -> None:
    for name, content in PACKAGE.items():
        (tmp_path / "src" / name).parent.mkdir(parents=True, exist_ok=True)
        (tmp_path / "src" / name).write_text(content, "utf-8", newline="\n")
    (tmp_path / "LICENSE").write_text("MIT", "utf-8")
    (tmp_path / "src" / "grainwire" / "__pycache__").mkdir()
    (tmp_path / "src" / "grainwire" / "__pycache__" / "client.pyc").write_bytes(b"")
    wheel = tmp_path / NAME

    write_wheel(wheel, PACKAGE | INFO)
    package_wheel.check_contents(wheel, tmp_path)

    write_wheel(wheel, packed)
    with pytest.raises(PackagingError, match=rf"source: {re.escape(named)}\.$"):
        package_wheel.check_contents(wheel, tmp_path)


def test_a_build_gives_the_same_bytes_whatever_the_caller_has_set(
    tmp_path: Path, monkeypatch: pytest.MonkeyPatch
) -> None:
    monkeypatch.setenv("SOURCE_DATE_EPOCH", "946684800")
    first = package_wheel.build_into(tmp_path / "first").read_bytes()
    monkeypatch.setenv("SOURCE_DATE_EPOCH", "1700000000")
    second = package_wheel.build_into(tmp_path / "second").read_bytes()

    assert first == second
    # The backend's version is in the wheel, so it is a pinned one.
    [backend] = re.findall(r"^hatchling==(.+)$", (package_wheel.CLIENT / "build-constraints.txt").read_text(), re.M)
    with zipfile.ZipFile(next((tmp_path / "first").glob("*.whl"))) as archive:
        [about] = [archive.read(name).decode() for name in archive.namelist() if name.endswith(".dist-info/WHEEL")]
    assert f"Generator: hatchling {backend}\n" in about


def test_the_archive_does_not_depend_on_the_machine_it_was_packed_on(tmp_path: Path) -> None:
    linux, windows = tmp_path / "linux.whl", tmp_path / "windows.whl"
    with zipfile.ZipFile(linux, "w", zipfile.ZIP_DEFLATED) as archive:
        for name, content in PACKAGE.items():
            archive.writestr(name, content)
    with zipfile.ZipFile(windows, "w") as archive:
        for name, content in reversed(PACKAGE.items()):
            entry = zipfile.ZipInfo(name, date_time=(2026, 12, 28, 9, 0, 0))
            entry.create_system = 0
            entry.external_attr = 0o100666 << 16
            archive.writestr(entry, content)
    assert linux.read_bytes() != windows.read_bytes()

    package_wheel.pack_again(linux)
    package_wheel.pack_again(windows)

    assert linux.read_bytes() == windows.read_bytes()
    with zipfile.ZipFile(linux) as archive:
        assert {name: archive.read(name).decode() for name in archive.namelist()} == PACKAGE


def test_a_wheel_that_a_build_here_does_not_give_is_refused(tmp_path: Path, monkeypatch: pytest.MonkeyPatch) -> None:
    def build(directory: Path) -> Path:
        write_wheel(directory / NAME, PACKAGE | INFO | {"grainwire/__init__.py": "x = 2\n"})
        return directory / NAME

    monkeypatch.setattr(package_wheel, "build_into", build)
    write_wheel(tmp_path / NAME, PACKAGE | INFO)

    with pytest.raises(PackagingError, match=r"differ, in grainwire/__init__\.py\.$"):
        package_wheel.check_rebuild(tmp_path / NAME)


def test_a_filter_of_the_caller_leaves_no_test_out(tmp_path: Path, monkeypatch: pytest.MonkeyPatch) -> None:
    tests = tmp_path / "tests"
    tests.mkdir()
    (tests / "test_two.py").write_text("def test_one(): pass\n\n\ndef test_other(): pass\n", "utf-8")
    monkeypatch.setenv("PYTEST_ADDOPTS", "-k 'not other'")

    report = package_wheel.run_pytest(Path(sys.executable), tests, tmp_path, {})

    assert package_wheel.count_tests(report) == (2, 0)


@pytest.mark.parametrize(
    "suite",
    [
        'tests="3" failures="1" errors="0" skipped="0"',
        'tests="3" failures="0" errors="1" skipped="0"',
        'tests="2" failures="0" errors="0" skipped="2"',
    ],
)
def test_a_run_with_a_failure_or_without_a_test_that_passed_is_no_result(tmp_path: Path, suite: str) -> None:
    report = tmp_path / "report.xml"
    report.write_text(f'<testsuites><testsuite name="pytest" {suite}/></testsuites>', "utf-8")

    with pytest.raises(PackagingError, match=r"\d tests passed, \d failed and \d had an error"):
        package_wheel.count_tests(report)


def test_only_a_repository_without_changes_has_a_commit_to_record(tmp_path: Path) -> None:
    def git(*arguments: str) -> str:
        identity = ("-c", "user.name=test", "-c", "user.email=test@example.com", "-c", "commit.gpgsign=false")
        return package_wheel.run("git", *identity, *arguments, cwd=tmp_path, capture=True)

    file = tmp_path / "file.ts"
    git("init", "--quiet")
    (tmp_path / ".gitattributes").write_text("*.ts text eol=lf\n", "utf-8")
    file.write_bytes(b"one\ntwo\n")
    git("add", ".")
    git("commit", "--quiet", "--message", "First.")
    commit = git("rev-parse", "HEAD").strip()

    # As the build on Windows leaves it.
    file.write_bytes(b"one\r\ntwo\r\n")
    assert package_wheel.clean_commit(tmp_path) == commit

    file.write_bytes(b"one\nthree\n")
    with pytest.raises(PackagingError, match=r"file\.ts"):
        package_wheel.clean_commit(tmp_path)
    git("add", ".")
    with pytest.raises(PackagingError, match=r"file\.ts"):
        package_wheel.clean_commit(tmp_path)

    git("reset", "--quiet", "--hard")
    (tmp_path / "new.ts").write_text("", "utf-8")
    with pytest.raises(PackagingError, match=r"new\.ts"):
        package_wheel.clean_commit(tmp_path)
